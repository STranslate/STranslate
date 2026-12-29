using Dapper;
using Microsoft.Data.Sqlite;
using STranslate.Core;
using System.IO;

namespace STranslate.Tests;

public sealed class HistoryPageSqlTests : IDisposable
{
    private readonly SqliteConnection _connection = new($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
    private readonly SqlService _sql;

    public HistoryPageSqlTests()
    {
        _connection.Open();
        _sql = new SqlService(_connection.ConnectionString);
        _sql.InitializeDB();
    }

    public void Dispose() => _connection.Dispose();

    [Theory]
    [InlineData("")]
    [InlineData("O'REILLY")]
    public async Task PagesPreserveStoredTimeAndIdOrderAcrossTiesWithoutReadingInvalidResults(string query)
    {
        string[] times =
        [
            "2026-01-01 12:00:00.000",
            "2026-01-01 12:00:00.1234567",
            "2026-01-01 12:00:00.0000000",
            "2026-01-01 12:00:00"
        ];
        var rows = Enumerable.Range(1, 311).Select(id => new
        {
            Id = (long)id,
            Time = times[id % times.Length],
            SourceText = id % 5 == 0 ? "other" : $"O'Reilly {id}"
        }).ToArray();
        _connection.Execute("""
            INSERT INTO History(Id, Time, SourceText, SourceLang, RawData)
            VALUES (@Id, @Time, @SourceText, 'English', 'invalid JSON')
            """, rows);

        var expected = rows.Where(row => row.SourceText.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(row => row.Time, StringComparer.Ordinal).ThenByDescending(row => row.Id).ToArray();
        Assert.Equal(expected.Select(row => row.Id), await _sql.GetMatchingHistoryIdsAsync(query, CancellationToken.None));
        HistoryModel? cursor = null;
        for (var offset = 0; offset < expected.Length; offset += 20)
        {
            var page = await _sql.GetHistoryPageAsync(query, cursor, 21, CancellationToken.None);
            Assert.Equal(Math.Min(21, expected.Length - offset), page.Length);
            Assert.Equal(expected.Skip(offset).Take(21).Select(row => row.Id), page.Select(row => row.Id));
            Assert.All(page, item =>
            {
                Assert.Empty(item.Data);
                Assert.Empty(item.SourceLang);
            });
            cursor = page[Math.Min(20, page.Length) - 1];
        }
        Assert.Empty(await _sql.GetHistoryPageAsync(query, cursor, 21, CancellationToken.None));
    }

    [Fact]
    public async Task DeletedCursorStillPagesAndSelectedDetailsRespectSelectionOrder()
    {
        await _sql.InitializeDBAsync();
        var time = new DateTime(2026, 1, 1).AddTicks(1234567);
        foreach (var text in new[] { "a", "b", "c", "d" })
            await _sql.InsertOrUpdateDataAsync(new HistoryModel
            {
                SourceText = text,
                SourceLang = "English",
                Time = time,
                Data = [new HistoryData { ServiceID = text }]
            }, 10);

        var page = await _sql.GetHistoryPageAsync("", null, 2, CancellationToken.None);
        Assert.Equal(time, page[0].Time);
        Assert.Empty(page[0].Data);
        var detail = await _sql.GetHistoryDetailAsync(page[0].Id, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("English", detail.SourceLang);
        Assert.Equal("d", Assert.Single(detail.Data).ServiceID);
        Assert.Empty(page[0].Data);

        var cursor = page[1];
        Assert.True(await _sql.DeleteDataAsync(cursor));
        Assert.Null(await _sql.GetHistoryDetailAsync(cursor.Id, CancellationToken.None));
        var next = await _sql.GetHistoryPageAsync("", cursor, 2, CancellationToken.None);
        Assert.Equal(["b", "a"], next.Select(item => item.SourceText));

        var details = new List<HistoryModel>();
        Assert.Throws<InvalidDataException>(() => _sql.ReadHistoryExport(
            [next[0].Id, cursor.Id, page[0].Id, next[1].Id], _ => Assert.Fail("记录缺失时不能写入表头"), details.Add, CancellationToken.None));
        Assert.Empty(details);
        Assert.True(_sql.ReadHistoryExport([next[0].Id, page[0].Id, next[1].Id],
            width => Assert.Equal(1, width), details.Add, CancellationToken.None));
        Assert.Equal(["b", "d", "a"], details.Select(item => Assert.Single(item.Data).ServiceID));
        Assert.False(_sql.ReadHistoryExport([], _ => Assert.Fail("选择为空"), _ => Assert.Fail("选择为空"), CancellationToken.None));
    }

    [Fact]
    public async Task BatchDeleteRollsBackEarlierChunksOnError()
    {
        _connection.Execute("""
            WITH RECURSIVE ids(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM ids WHERE n < 150)
            INSERT INTO History(Id, Time, SourceText) SELECT n, '2026-01-01', 'match' FROM ids;
            CREATE TRIGGER block_delete BEFORE DELETE ON History WHEN OLD.Id = 1
            BEGIN SELECT RAISE(ABORT, 'locked'); END;
            """);
        var ids = await _sql.GetMatchingHistoryIdsAsync("match", CancellationToken.None);
        await Assert.ThrowsAsync<SqliteException>(() => _sql.DeleteHistoryIdsAsync(ids, CancellationToken.None));
        Assert.Equal(150, await _sql.GetCountAsync());
        _connection.Execute("DROP TRIGGER block_delete");
        Assert.Equal(150, await _sql.DeleteHistoryIdsAsync(ids, CancellationToken.None));
        Assert.Equal(0, await _sql.GetCountAsync());
    }

    [Fact]
    public async Task CancelledReadsDoNotReturnPagesOrDetails()
    {
        var token = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sql.GetMatchingHistoryIdsAsync("match", token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sql.DeleteHistoryIdsAsync([1], token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sql.GetHistoryPageAsync("", null, 20, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sql.GetHistoryDetailAsync(1, token));
        Assert.ThrowsAny<OperationCanceledException>(() => _sql.ReadHistoryExport([1], _ => Assert.Fail("已取消"), _ => Assert.Fail("已取消"), token));
    }
}
