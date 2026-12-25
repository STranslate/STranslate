using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.ViewModels.Pages;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 只在独立检查中遍历全部页面并读取对照数据，不把这些操作计入 D 场景。
    private static async Task VerifyHistoryPagesAsync(string samples)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(samples, BaselineSamples.Database),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        var all = db.Query<HistoryModel>("SELECT Id, Time, SourceText FROM History ORDER BY Time DESC, Id DESC").ToArray();
        var matches = all.Where(row => row.SourceText.Contains(BaselineSamples.Query, StringComparison.Ordinal)).ToArray();
        if (all.Length != BaselineSamples.Rows || matches.Length != BaselineSamples.Rows / 10)
            throw new InvalidDataException();

        using var scope = Get<IServiceScopeFactory>().CreateScope();
        var vm = scope.ServiceProvider.GetRequiredService<HistoryViewModel>();
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        Task Load(string name) => (Task)typeof(HistoryViewModel).GetProperty(name, flags)!.GetValue(vm)!;
        await Load("ListLoadTask");
        await VerifyHistoryRowsAsync(vm, all);

        // 先触发一次立即刷新，再连续输入，既检查过期请求，也覆盖最后一次输入的防抖路径。
        vm.SearchText = "train";
        var refresh = vm.RefreshCommand.ExecuteAsync(null);
        var stale = false;
        vm.HistoryItems.CollectionChanged += (_, args) =>
        {
            if (args.NewItems?.OfType<HistoryModel>().Any(row => !row.SourceText.Contains(BaselineSamples.Query)) == true)
                stale = true;
        };
        vm.SearchText = "no such station";
        vm.SearchText = BaselineSamples.Query;
        await Task.WhenAll(refresh, Load("ListLoadTask"));
        await VerifyHistoryRowsAsync(vm, matches);
        if (stale || vm.SearchText != BaselineSamples.Query) throw new InvalidDataException();

        var rows = vm.HistoryItems;
        HistoryModel[] selected = [rows.ElementAt(20), rows.Last(), rows.ElementAt(1)];
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.SelectedItem) && vm.SelectedItem is { } published &&
                published.Id != vm.SelectedListItem?.Id) stale = true;
        };
        Task Select(HistoryModel row)
        {
            vm.SelectedListItem = row;
            return Load("DetailLoadTask");
        }

        await Task.WhenAll(Select(selected[0]), Select(selected[1]), Select(selected[2]));
        await Idle();
        if (stale || vm.SelectedListItem != selected[^1] || vm.SelectedItem is not { } detail ||
            detail.Id != selected[^1].Id)
            throw new InvalidDataException();

        // 跨页、非列表顺序多选，比较详情与 CSV，确保没有把摘要直接送入导出。
        foreach (var row in selected) vm.SelectedItems.Add(row);
        var expected = selected.Select(row =>
            db.QuerySingle<HistoryModel>("SELECT * FROM History WHERE Id = @Id", new { row.Id })).ToArray();
        if (detail.RawData != expected[^1].RawData)
            throw new InvalidDataException();
        await CheckHistoryCsvAsync(vm, expected, selectedOnly: true);
        var complete = db.Query<HistoryModel>("SELECT * FROM History ORDER BY Id").ToArray();
        if (complete.Length != BaselineSamples.Rows || complete.Sum(row => row.Data.Count) != BaselineSamples.Results)
            throw new InvalidDataException();
        await CheckHistoryCsvAsync(vm, complete, selectedOnly: false);
        if (rows.Any(row => row.Data.Count != 0)) throw new InvalidDataException();
        Console.WriteLine("快速切换搜索与选中项、详情、跨页多选和全库导出检查通过。");
    }

    // 在独立进程里核对字节并输出摘要，便于对照 5.2 的原始格式与流式版本。
    private static async Task CheckHistoryCsvAsync(HistoryViewModel vm, HistoryModel[] expected, bool selectedOnly)
    {
        foreach (var details in new[] { false, true })
        {
            var path = Path.Combine(DataLocation.CacheDirectory, $"check-{expected.Length}-{details}.csv");
            await ExportHistoryAsync(vm, path, selectedOnly, details);
            var actual = await File.ReadAllBytesAsync(path);
            var csv = HistoryCsvHelper.BuildCsv(expected, HistoryLanguage(vm), details);
            if (!actual.AsSpan().StartsWith(Encoding.UTF8.Preamble) ||
                !actual.AsSpan(Encoding.UTF8.Preamble.Length).SequenceEqual(Encoding.UTF8.GetBytes(csv)))
                throw new InvalidDataException();
            Console.WriteLine($"CSV rows={expected.Length} details={details} bytes={actual.Length} SHA-256 {Convert.ToHexString(SHA256.HashData(actual))}");
        }
    }

    private static async Task VerifyHistoryRowsAsync(HistoryViewModel vm, HistoryModel[] expected)
    {
        const int size = 20;
        var pages = 0;
        for (var offset = 0; offset < expected.Length; offset += size)
        {
            if (offset > 0)
            {
                if (!vm.LoadMoreCommand.CanExecute(null)) throw new InvalidDataException();
                await vm.LoadMoreCommand.ExecuteAsync(null);
            }
            var count = Math.Min(offset + size, expected.Length);
            if (vm.TotalCount != BaselineSamples.Rows || vm.HistoryItems.Count() != count ||
                vm.HistoryItems.Any(row => row.Data.Count != 0 || row.SourceLang.Length != 0 || row.TargetLang.Length != 0) ||
                !vm.HistoryItems.Select(row => (row.Time, row.Id, row.SourceText))
                    .SequenceEqual(expected.Take(count).Select(row => (row.Time, row.Id, row.SourceText))))
                throw new InvalidDataException();
            pages++;
        }

        if (vm.LoadMoreCommand.CanExecute(null)) throw new InvalidDataException();
        Console.WriteLine($"已核对 {pages} 页、{expected.Length} 条摘要，时间与 ID 顺序一致，无重漏。");
    }
}
