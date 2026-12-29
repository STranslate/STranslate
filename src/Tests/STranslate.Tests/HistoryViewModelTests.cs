using STranslate.Core;
using STranslate.Helpers;
using STranslate.ViewModels.Pages;
using STranslate.Views.Pages;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class HistoryViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowExportAllowsDispatcherToReturnAndTranslationToCancelOrCommit(bool cancel)
    {
        // 使用应用默认的 SQLite 日志模式。保持读快照，直到 UI 发起写入并交还控制权。
        await using var db = await HistoryDatabase.CreateAsync("original");
        using var cancellation = new CancellationTokenSource();
        using var finishExport = new ManualResetEventSlim();
        var writingRow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var export = Task.Run(() => db.Sql.ReadHistoryExport(null, _ => { }, row =>
        {
            Assert.Equal("original", row.SourceText);
            writingRow.SetResult();
            Assert.True(finishExport.Wait(TimeSpan.FromSeconds(10)));
        }, CancellationToken.None));

        var update = new HistoryModel
        {
            SourceText = "new", Time = DateTime.Now,
            Data = [new() { ServiceID = "test", TransResult = new() { Text = "译文" } }]
        };
        Task write = null!;
        try
        {
            await writingRow.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WpfUiCollection.Run(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                write = db.Sql.MergeTranslationDataAsync(update, 10, _ =>
                {
                    Assert.False(dispatcher.CheckAccess());
                    return true;
                }, cancellation.Token);
            });
            Assert.False(write.IsCompleted);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            finishExport.Set();
            Assert.True(await export);
        }

        if (!cancel) await write;
        Assert.Equal(cancel ? 1 : 2, await db.Sql.GetCountAsync());
    }

    [Fact]
    public async Task RefreshKeepsTheKeywordAndRequeriesMatchingRecords()
    {
        await using var db = await HistoryDatabase.CreateAsync("needle old", "unrelated");
        // 查询路径不使用通知或语言资源。
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        model.SearchText = "needle";
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("needle old", Assert.Single(model.HistoryItems).SourceText);
        model.SelectedListItem = model.HistoryItems.First();
        await model.DetailLoadTask;
        model.SelectedItems.Add(model.HistoryItems.First());

        await db.AddAsync("needle new");
        await db.AddAsync("another unrelated");
        await model.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("needle", model.SearchText);
        Assert.Equal(2, model.HistoryItems.Count());
        Assert.All(model.HistoryItems, item => Assert.Contains("needle", item.SourceText));
        Assert.Equal(4, model.TotalCount);
        Assert.Null(model.SelectedItem);
        Assert.Empty(model.SelectedItems);
        Assert.False(model.LoadMoreCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("missing", "unrelated", 0)]
    [InlineData("O'Reilly", "O'Reilly guide", 1)]
    [InlineData("x' OR 1=1 --", "unrelated", 0)]
    public async Task RefreshDoesNotRestoreUnfilteredRowsForEmptyOrQuotedSearchResults(
        string query, string text, int expectedCount)
    {
        await using var db = await HistoryDatabase.CreateAsync(text, "other text");
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        model.SearchText = query;
        await model.RefreshCommand.ExecuteAsync(null);
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(query, model.SearchText);
        Assert.Equal(expectedCount, model.HistoryItems.Count());
        Assert.False(model.LoadMoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task ClearingTheFilterRestoresNormalPagingWithoutMixingSearchResults()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(0, 45).Select(index => (index < 25 ? "needle " : "other ") + index).ToArray());
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        model.SearchText = "needle";
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(20, model.HistoryItems.Count());
        Assert.Equal(45, model.TotalCount);
        Assert.True(model.LoadMoreCommand.CanExecute(null));
        await model.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(Enumerable.Range(1, 25).Reverse().Select(id => (long)id), model.HistoryItems.Select(item => item.Id));
        Assert.False(model.LoadMoreCommand.CanExecute(null));
        Assert.All(model.HistoryItems, item => Assert.Contains("needle", item.SourceText));

        model.SearchText = "";
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(20, model.HistoryItems.Count());
        Assert.True(model.LoadMoreCommand.CanExecute(null));
        await model.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(40, model.HistoryItems.Count());
        await model.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(45, model.HistoryItems.Count());
        Assert.Equal(Enumerable.Range(1, 45).Reverse().Select(id => (long)id), model.HistoryItems.Select(item => item.Id));
        Assert.False(model.LoadMoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task RefreshCancelsPendingDebouncedSearchAndKeepsTheLatestKeyword()
    {
        await using var db = await HistoryDatabase.CreateAsync("first", "latest", "other");
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        model.SearchText = "first";
        model.SearchText = "latest";
        await model.RefreshCommand.ExecuteAsync(null);
        var extraPublications = 0;
        model.HistoryItems.CollectionChanged += (_, _) => extraPublications++;
        await Task.Delay(650);
        Assert.Equal("latest", model.SearchText);
        Assert.Equal("latest", Assert.Single(model.HistoryItems).SourceText);
        Assert.Equal(0, extraPublications);
    }

    [Fact]
    public async Task ListSelectAllExportsEveryMatchWithoutLoadingOtherPagesOrChangingTextBoxSelection()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 50).Select(i => (i <= 45 ? "match " : "other ") + i).ToArray());
        Task test = null!;
        WpfUiCollection.Run(() => test = VerifyAsync());
        await test.WaitAsync(TimeSpan.FromSeconds(15));

        async Task VerifyAsync()
        {
            using var model = new ExportViewModel(db.Sql);
            await model.ListLoadTask;
            var page = new HistoryPage(model);
            var list = Assert.IsType<ListBox>(page.FindName("PART_HistoryList"));
            var search = Assert.IsType<TextBox>(page.FindName("PART_SearchBox"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            // WPF 为 ListBox 单独注册了 Ctrl+A，和文本框的 ApplicationCommands.SelectAll 不同。
            var selectAll = Assert.IsAssignableFrom<RoutedCommand>(typeof(ListBox)
                .GetField("SelectAllCommand", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
            selectAll.Execute(null, list);
            Assert.Equal(20, model.SelectedCount);
            model.SearchText = "MATCH";
            await model.RefreshCommand.ExecuteAsync(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ApplicationCommands.SelectAll.Execute(null, search);
            Assert.Equal("MATCH", search.SelectedText);
            Assert.Equal(0, model.SelectedCount);

            selectAll.Execute(null, list);
            await Assert.IsAssignableFrom<Task>(model.SelectAllMatchesCommand.ExecutionTask);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(50, model.TotalCount);
            Assert.Equal(45, model.SelectedCount);
            Assert.Equal(20, list.Items.Count);
            Assert.Equal(20, list.SelectedItems.Count);
            Assert.True(model.CanExportHistory);
            Assert.InRange(db.Sql.DetailReads, 0, 2);
            Assert.All(model.HistoryItems, row => Assert.Empty(row.Data));

            await model.LoadMoreCommand.ExecuteAsync(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(40, list.SelectedItems.Count);
            Assert.Equal(45, model.SelectedCount);
            Assert.True(await model.TryExportAsync(true, () => db.ExportPath));
            Assert.Equal(Enumerable.Range(1, 45).Reverse().Select(i => i.ToString()),
                File.ReadLines(db.ExportPath).Skip(1).Select(line => line.Split(',')[1]));
            Assert.Equal(0, model.SelectedCount);
            Assert.Empty(list.SelectedItems);
            Assert.Equal(40, list.Items.Count);
            Assert.True(await model.TryExportAsync(false, () => db.ExportPath));
            Assert.Equal(51, File.ReadLines(db.ExportPath).Count());
        }
    }

    [Fact]
    public async Task DeleteAllMatchesUsesTheConfirmedIdsAndKeepsNewRowsAndOtherKeywords()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 45).Select(i => $"match {i}").Append("other").ToArray());
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        model.SearchText = "match";
        await model.RefreshCommand.ExecuteAsync(null);
        await model.SelectAllMatchesCommand.ExecuteAsync(null);
        Assert.Equal(45, model.SelectedCount);
        Assert.Equal(20, model.SelectedItems.Count);
        Assert.Equal(0, db.Sql.DetailReads);
        Assert.Null(await model.TryDeleteSelectedAsync(_ => Task.FromResult(false)));
        Assert.Equal(45, model.SelectedCount);
        var summary = await model.TryDeleteSelectedAsync(async count =>
        {
            Assert.Equal(45, count);
            await db.AddAsync("match new");
            return true;
        });

        Assert.Equal((45, 0), summary);
        Assert.Equal("match", model.SearchText);
        Assert.Equal(2, model.TotalCount);
        Assert.Equal("match new", Assert.Single(model.HistoryItems).SourceText);
        Assert.Equal(0, model.SelectedCount);
        Assert.Empty(model.SelectedItems);
        Assert.False(model.CanExportHistory);
    }

    [Fact]
    public async Task ManualReselectionAndRefreshDropTheCrossPageSelection()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 25).Select(i => $"match {i}").ToArray());
        using var model = new ExportViewModel(db.Sql);
        model.SearchText = "match";
        await model.RefreshCommand.ExecuteAsync(null);
        await model.SelectAllMatchesCommand.ExecuteAsync(null);
        Assert.Null(await model.TryDeleteSelectedAsync(_ =>
        {
            model.SelectedItems.Clear();
            model.SelectedItems.Add(model.HistoryItems.First());
            return Task.FromResult(true);
        }));
        Assert.Equal(1, model.SelectedCount);
        Assert.True(await model.TryExportAsync(true, () => db.ExportPath));
        Assert.Equal(2, File.ReadLines(db.ExportPath).Count());
        await model.SelectAllMatchesCommand.ExecuteAsync(null);
        Assert.Equal(25, model.SelectedCount);
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(0, model.SelectedCount);
        Assert.Equal(25, model.TotalCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingHistoryPageDropsCompletedAndPendingCrossPageSelections(bool pending)
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 45).Select(i => $"match {i}").ToArray());
        Task test = null!;
        WpfUiCollection.Run(() => test = VerifyAsync());
        await test.WaitAsync(TimeSpan.FromSeconds(15));

        async Task VerifyAsync()
        {
            using var model = new HistoryViewModel(db.Sql, null!, null!);
            var page = new HistoryPage(model);
            model.SearchText = "match";
            await model.RefreshCommand.ExecuteAsync(null);
            var delayed = pending ? db.Sql.PauseSelection() : null;
            var selectAll = model.SelectAllMatchesCommand.ExecuteAsync(null);
            if (!pending)
            {
                await selectAll;
                Assert.Equal(45, model.SelectedCount);
                Assert.Equal(20, model.SelectedItems.Count);
            }

            page.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            if (delayed != null)
            {
                Assert.True(delayed.Token.IsCancellationRequested);
                delayed.Completion.SetResult([1, 2]);
                await selectAll;
            }
            Assert.Equal(0, model.SelectedCount);
            Assert.Null(model.SelectedListItem);
            Assert.False(model.CanExportHistory);
            Assert.Null(await model.TryDeleteSelectedAsync(_ => throw new InvalidOperationException()));
            Assert.Equal("match", model.SearchText);
            Assert.Equal(20, model.HistoryItems.Count());
            await model.DetailLoadTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSelectAllBlocksPartialOperationsAndCannotOverwriteNewerSelection(bool dispose)
    {
        await using var db = await HistoryDatabase.CreateAsync("match", "another");
        using var model = new ExportViewModel(db.Sql);
        model.SearchText = "match";
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedItems.Add(model.HistoryItems.First());
        var query = db.Sql.PauseSelection();
        var pending = model.SelectAllMatchesCommand.ExecuteAsync(null);
        Assert.False(model.CanExportHistory);
        Assert.Null(await model.TryExportAsync(true, () => throw new InvalidOperationException()));
        Assert.Null(await model.TryDeleteSelectedAsync(_ => throw new InvalidOperationException()));

        if (dispose) model.Dispose();
        else
        {
            model.SearchText = "another";
            await model.RefreshCommand.ExecuteAsync(null);
            model.SelectedItems.Add(model.HistoryItems.First());
            Assert.True(model.CanExportHistory);
        }
        Assert.True(query.Token.IsCancellationRequested);
        query.Completion.SetResult([1, 2]);
        await pending;
        if (!dispose)
        {
            Assert.Equal(1, model.SelectedCount);
            Assert.Same(model.HistoryItems.First(), Assert.Single(model.SelectedItems));
        }
        Assert.Equal(0, model.ExportCalls);
    }

    [Fact]
    public async Task SummariesRemainLightweightWhenSelectingAndExportingAcrossPages()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 40).Select(index => $"needle {index}").ToArray());
        using var model = new ExportViewModel(db.Sql) { ExportRequestDetails = true };
        await model.ListLoadTask;
        Assert.Null(model.SelectedItem);
        Assert.Equal(0, db.Sql.DetailReads);
        Assert.Equal(20, model.HistoryItems.Count());
        var summary = model.HistoryItems.First();
        model.SelectedListItem = summary;
        model.SelectedItems.Add(summary);
        await model.DetailLoadTask;
        Assert.Equal(1, db.Sql.DetailReads);
        var detail = Assert.IsType<HistoryModel>(model.SelectedItem);
        Assert.NotSame(summary, detail);
        Assert.Equal(summary.Id, detail.Id);
        Assert.Equal(summary.SourceText, Assert.Single(detail.Data).RequestText);

        await model.LoadMoreCommand.ExecuteAsync(null);
        Assert.False(model.LoadMoreCommand.CanExecute(null));
        Assert.Same(detail, model.SelectedItem);
        model.SelectedItems.Add(model.HistoryItems.Last());
        model.SelectedItems.Add(model.HistoryItems.ElementAt(2));
        model.SelectedItems.Add(summary);
        Assert.True(await model.TryExportAsync(true, () => db.ExportPath));
        Assert.Empty(model.SelectedItems);
        var rows = (await File.ReadAllLinesAsync(db.ExportPath)).Skip(1).Select(row => row.Split(',')).ToArray();
        Assert.Equal(new[] { "40", "1", "38" }, rows.Select(fields => fields[1]));
        Assert.All(rows, fields => Assert.Equal(fields[5], fields[8]));
        Assert.All(model.HistoryItems, item =>
        {
            Assert.Empty(item.Data);
            Assert.Empty(item.SourceLang);
        });
        model.SelectedListItem = null;
        Assert.Null(model.SelectedItem);
    }

    [Fact]
    public async Task MissingSelectedRowPreventsPartialExportAndKeepsSelection()
    {
        await using var db = await HistoryDatabase.CreateAsync("kept", "removed");
        using var model = new ExportViewModel(db.Sql);
        await model.ListLoadTask;
        var first = model.HistoryItems.First();
        model.SelectedItems.Add(first);
        model.SelectedItems.Add(model.HistoryItems.Last());
        Assert.True(await db.Sql.DeleteDataAsync(first));

        await Assert.ThrowsAsync<InvalidDataException>(() => model.TryExportAsync(true, () => db.ExportPath));
        Assert.False(File.Exists(db.ExportPath));
        Assert.Equal(2, model.SelectedItems.Count);
    }

    [Fact]
    public async Task CancelledDialogSkipsExportAndAllHistoryIgnoresTheFilter()
    {
        await using var db = await HistoryDatabase.CreateAsync("one", "two");
        using var model = new ExportViewModel(db.Sql);
        await model.ListLoadTask;
        model.SearchText = "one";
        await model.RefreshCommand.ExecuteAsync(null);
        model.SelectedItems.Add(Assert.Single(model.HistoryItems));

        Assert.Null(await model.TryExportAsync(false, () => null));
        Assert.Null(await model.TryExportAsync(true, () => null));
        Assert.Equal(0, model.ExportCalls);
        Assert.True(await model.TryExportAsync(false, () => db.ExportPath));
        Assert.Equal(3, File.ReadAllLines(db.ExportPath).Length);
        Assert.Single(model.SelectedItems);
    }

    [Fact]
    public async Task SelectionChangeCancelsPendingExportAndPreservesNewSelection()
    {
        await using var db = await HistoryDatabase.CreateAsync("old", "new");
        using var model = new ExportViewModel(db.Sql) { Pause = true };
        await model.ListLoadTask;
        model.SelectedItems.Add(model.HistoryItems.First());
        var pending = model.TryExportAsync(true, () => db.ExportPath);
        Assert.Equal(1, model.ExportCalls);
        model.SelectedItems.Clear();
        model.SelectedItems.Add(model.HistoryItems.Last());
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(model.HistoryItems.Last(), Assert.Single(model.SelectedItems));
        Assert.False(File.Exists(db.ExportPath));
    }

    private sealed class ExportViewModel(SqlService sql) : HistoryViewModel(sql, null!, null!)
    {
        private readonly SqlService _sql = sql;
        public int ExportCalls { get; private set; }
        public bool Pause { get; init; }

        internal override async Task<bool> ExportToFileAsync(string path, IReadOnlyList<long>? ids,
            bool includeRequestDetails, CancellationToken token)
        {
            ExportCalls++;
            if (Pause) await Task.Delay(Timeout.Infinite, token);
            return await HistoryCsvHelper.ExportAsync(_sql, path, ids, code => code ?? "", includeRequestDetails, token);
        }
    }

    [Fact]
    public async Task OlderSearchAndScrollCannotPublishAfterNewerSearchCompletes()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 22).Select(index => $"latest {index}").Append("older").ToArray());
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;

        var scroll = db.Sql.PausePage();
        var oldScroll = model.LoadMoreCommand.ExecuteAsync(null);
        Assert.False(model.LoadMoreCommand.CanExecute(null));
        model.SearchText = "older";
        Assert.True(scroll.Token.IsCancellationRequested);
        Assert.Empty(model.HistoryItems);
        var search = db.Sql.PausePage();
        var oldSearch = model.RefreshCommand.ExecuteAsync(null);
        model.SearchText = "latest";
        Assert.True(search.Token.IsCancellationRequested);
        await model.ListLoadTask;
        Assert.Equal(20, model.HistoryItems.Count());
        Assert.True(model.LoadMoreCommand.CanExecute(null));
        await model.LoadMoreCommand.ExecuteAsync(null);

        search.Completion.SetResult([new HistoryModel { Id = 100 }]);
        await oldSearch;
        scroll.Completion.SetResult([new HistoryModel { Id = 101 }]);
        await oldScroll;
        Assert.Equal(22, model.HistoryItems.Count());
        Assert.All(model.HistoryItems, row => Assert.StartsWith("latest", row.SourceText));
        Assert.False(model.LoadMoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task RepeatedSelectionIgnoresEarlierDetailsEvenForTheSameRow()
    {
        await using var db = await HistoryDatabase.CreateAsync("one", "two");
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        var row = model.HistoryItems.First();
        var first = db.Sql.PauseDetail();
        model.SelectedListItem = row;
        var firstTask = model.DetailLoadTask;
        var second = db.Sql.PauseDetail();
        model.SelectedListItem = model.HistoryItems.Last();
        var secondTask = model.DetailLoadTask;

        model.SelectedListItem = row;
        await model.DetailLoadTask;
        var latest = Assert.IsType<HistoryModel>(model.SelectedItem);
        Assert.True(first.Token.IsCancellationRequested);
        Assert.True(second.Token.IsCancellationRequested);
        second.Completion.SetResult(new HistoryModel { Id = 1 });
        await secondTask;
        first.Completion.SetResult(new HistoryModel { Id = row.Id });
        await firstTask;
        Assert.Same(latest, model.SelectedItem);
        Assert.Same(row, model.SelectedListItem);
        Assert.Empty(row.Data);
    }

    [Fact]
    public async Task DeletingAnEntirePageLoadsTheNextAndCancelsPendingDetails()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 21).Select(index => $"needle {index}").ToArray());
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        var rows = model.HistoryItems.Select(row => row).ToArray();
        var delayed = db.Sql.PauseDetail();
        model.SelectedListItem = rows[0];
        var oldDetail = model.DetailLoadTask;
        foreach (var row in rows) model.SelectedItems.Add(row);
        var scroll = db.Sql.PausePage();
        var oldScroll = model.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(20, await model.DeleteRowsAsync(rows));
        Assert.True(delayed.Token.IsCancellationRequested);
        Assert.True(scroll.Token.IsCancellationRequested);
        delayed.Completion.SetResult(rows[0]);
        scroll.Completion.SetResult(rows);
        await Task.WhenAll(oldDetail, oldScroll);
        Assert.Null(model.SelectedListItem);
        Assert.Null(model.SelectedItem);
        Assert.Empty(model.SelectedItems);
        Assert.Equal(1, model.TotalCount);
        Assert.Equal(1, Assert.Single(model.HistoryItems).Id);
        Assert.False(model.LoadMoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task SearchAndDisposalPreventLatePublications()
    {
        await using var db = await HistoryDatabase.CreateAsync("first", "other");
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        var row = model.HistoryItems.First();
        var detail = db.Sql.PauseDetail();
        model.SelectedListItem = row;
        var oldDetail = model.DetailLoadTask;
        model.SearchText = "first";
        Assert.True(detail.Token.IsCancellationRequested);
        detail.Completion.SetResult(row);
        await oldDetail;
        Assert.Null(model.SelectedItem);

        var page = db.Sql.PausePage();
        var pending = model.RefreshCommand.ExecuteAsync(null);
        model.Dispose();
        Assert.True(page.Token.IsCancellationRequested);
        page.Completion.SetResult([row]);
        await pending;
        Assert.Empty(model.HistoryItems);
        Assert.Null(model.SelectedItem);
        Assert.False(model.LoadMoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task FailedReadsDoNotPreventRetryAndDisposalCancelsTheLastSelection()
    {
        await using var db = await HistoryDatabase.CreateAsync("first", "other");
        var page = db.Sql.PausePage();
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        page.Completion.SetException(new InvalidDataException());
        await model.ListLoadTask;
        Assert.Empty(model.HistoryItems);

        await model.RefreshCommand.ExecuteAsync(null);
        var detail = db.Sql.PauseDetail();
        model.SelectedListItem = model.HistoryItems.First();
        detail.Completion.SetException(new InvalidDataException());
        await model.DetailLoadTask;
        Assert.Null(model.SelectedItem);
        var last = db.Sql.PauseDetail();
        model.SelectedListItem = model.HistoryItems.Last();
        var pending = model.DetailLoadTask;
        model.Dispose();
        Assert.True(last.Token.IsCancellationRequested);
        last.Completion.SetResult(new HistoryModel { Id = 1 });
        await pending;
        Assert.Null(model.SelectedItem);
    }

    // 故意忽略取消，让测试决定返回次序，验证请求版本检查不依赖数据库及时停止。
    private sealed class DelayedRead<T>
    {
        public TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public Task<T> Start(CancellationToken token)
        {
            Token = token;
            return Completion.Task;
        }
    }

    private sealed class TestSqlService(string connectionString) : SqlService(connectionString)
    {
        private DelayedRead<HistoryModel[]>? _page;
        private DelayedRead<List<long>>? _selection;
        private DelayedRead<HistoryModel?>? _detail;
        public int DetailReads { get; private set; }

        public DelayedRead<HistoryModel[]> PausePage() => _page = new();
        public DelayedRead<List<long>> PauseSelection() => _selection = new();
        public DelayedRead<HistoryModel?> PauseDetail() => _detail = new();

        internal override Task<List<long>> GetMatchingHistoryIdsAsync(string query, CancellationToken token)
        {
            var delay = _selection;
            _selection = null;
            return delay?.Start(token) ?? base.GetMatchingHistoryIdsAsync(query, token);
        }

        internal override Task<HistoryModel[]> GetHistoryPageAsync(
            string query, HistoryModel? cursor, int pageSize, CancellationToken token)
        {
            var delay = _page;
            _page = null;
            return delay?.Start(token) ?? base.GetHistoryPageAsync(query, cursor, pageSize, token);
        }

        internal override Task<HistoryModel?> GetHistoryDetailAsync(long id, CancellationToken token)
        {
            DetailReads++;
            var delay = _detail;
            _detail = null;
            return delay?.Start(token) ?? base.GetHistoryDetailAsync(id, token);
        }
    }

    private sealed class HistoryDatabase(string directory, TestSqlService sql) : IAsyncDisposable
    {
        internal TestSqlService Sql { get; } = sql;
        internal string ExportPath => Path.Combine(directory, "history.csv");
        internal static async Task<HistoryDatabase> CreateAsync(params string[] texts)
        {
            var directory = Path.Combine(Path.GetTempPath(), "STranslate-history-search-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var sql = new TestSqlService($"Data Source={Path.Combine(directory, "history.db")};Pooling=False");
            await sql.InitializeDBAsync();
            var database = new HistoryDatabase(directory, sql);
            foreach (var text in texts) await database.AddAsync(text);
            return database;
        }
        internal Task AddAsync(string text) => Sql.InsertOrUpdateDataAsync(new HistoryModel
        {
            SourceText = text, SourceLang = "English", TargetLang = "ChineseSimplified",
            Time = new DateTime(2026, 12, 25, 12, 0, 0),
            Data = [new() { ServiceID = "sample", RequestText = text }]
        }, 1000);
        public ValueTask DisposeAsync()
        {
            foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
            return ValueTask.CompletedTask;
        }
    }
}
