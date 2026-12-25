using STranslate.Core;
using STranslate.ViewModels.Pages;
using System.IO;

namespace STranslate.Tests;

public class HistoryViewModelTests
{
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
    public async Task SummariesRemainLightweightWhenSelectingAndExportingAcrossPages()
    {
        await using var db = await HistoryDatabase.CreateAsync(
            Enumerable.Range(1, 40).Select(index => $"needle {index}").ToArray());
        using var model = new HistoryViewModel(db.Sql, null!, null!);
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
        var export = await model.GetSelectedDetailsAsync();
        Assert.NotNull(export);
        Assert.Equal(new long[] { 40, 1, 38 }, export.Select(item => item.Id));
        Assert.All(export, item => Assert.Equal(item.SourceText, Assert.Single(item.Data).RequestText));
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
        using var model = new HistoryViewModel(db.Sql, null!, null!);
        await model.ListLoadTask;
        var first = model.HistoryItems.First();
        model.SelectedItems.Add(first);
        model.SelectedItems.Add(model.HistoryItems.Last());
        Assert.True(await db.Sql.DeleteDataAsync(first));

        Assert.Null(await model.GetSelectedDetailsAsync());
        Assert.Equal(2, model.SelectedItems.Count);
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
        private DelayedRead<HistoryModel?>? _detail;
        public int DetailReads { get; private set; }

        public DelayedRead<HistoryModel[]> PausePage() => _page = new();
        public DelayedRead<HistoryModel?> PauseDetail() => _detail = new();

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
