using Dapper;
using Microsoft.Data.Sqlite;
using STranslate.Core;
using System.IO;

namespace STranslate.Tests;

public sealed class HistoryExportSqlTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("STranslate_HistoryExport_");
    private readonly SqliteConnection _writer;
    private readonly SqlService _sql;

    public HistoryExportSqlTests()
    {
        _writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory.FullName, "history.db"),
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        _writer.Open();
        Assert.Equal("wal", _writer.ExecuteScalar<string>("PRAGMA journal_mode = WAL"));
        _sql = new SqlService(_writer.ConnectionString);
        _sql.InitializeDB();
    }

    public void Dispose()
    {
        _writer.Dispose();
        _directory.Delete(recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeaderAndAllPagesUseSameReadSnapshotDuringWrites(bool selected)
    {
        // 主键有空洞，最宽的行在最后一页。另一个连接在表头和第一行分别提交修改。
        _writer.Execute("""
            WITH RECURSIVE ids(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM ids WHERE i < 513)
            INSERT INTO History(Id, Time, SourceText, RawData)
            SELECT i * 2, '2026-01-01', 'original', CASE WHEN i = 513 THEN '[{},{}]' ELSE '[]' END FROM ids
            """);
        var expected = Enumerable.Range(1, 513).Select(i => (long)i * 2).ToArray();
        var seen = new List<long>();
        Assert.True(_sql.ReadHistoryExport(selected ? expected : null, width =>
        {
            Assert.Equal(2, width);
            _writer.Execute("UPDATE History SET SourceText = 'changed', RawData = '[{},{},{}]' WHERE Id = 1026");
        }, row =>
        {
            if (seen.Count == 0)
                _writer.Execute("""
                    DELETE FROM History WHERE Id = 1024;
                    INSERT INTO History(Time, SourceText, RawData) VALUES ('2026-01-02', 'new', '[{}]');
                    """);
            Assert.Equal("original", row.SourceText);
            Assert.Equal(row.Id == 1026 ? 2 : 0, row.Data.Count);
            seen.Add(row.Id);
        }, CancellationToken.None));

        Assert.Equal(expected, seen);
        Assert.Equal(2, _writer.ExecuteScalar<int>("SELECT COUNT(*) FROM History WHERE SourceText <> 'original'"));
    }

    [Fact]
    public void LargeSelectionUsesOnlyRequestedRowsInSelectionOrderAndRejectsMissingIdsBeforeHeader()
    {
        _writer.Execute("""
            WITH RECURSIVE ids(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM ids WHERE i < 2051)
            INSERT INTO History(Id, Time, RawData)
            SELECT i, '2026-01-01', CASE i WHEN 1 THEN 'invalid' WHEN 2 THEN '[{}]' ELSE '[]' END FROM ids
            """);
        var ids = Enumerable.Range(2, 2050).Reverse().Select(i => (long)i).ToArray();
        var seen = new List<long>();
        Assert.True(_sql.ReadHistoryExport(ids, width => Assert.Equal(1, width),
            row => seen.Add(row.Id), CancellationToken.None));
        Assert.Equal(ids, seen);

        _writer.Execute("DELETE FROM History WHERE Id = 2");
        Assert.Throws<InvalidDataException>(() => _sql.ReadHistoryExport(ids,
            _ => Assert.Fail("选中记录已删除"), _ => Assert.Fail("选中记录已删除"), CancellationToken.None));
        Assert.Throws<SqliteException>(() => _sql.ReadHistoryExport(null,
            _ => Assert.Fail("结果 JSON 损坏"), _ => Assert.Fail("结果 JSON 损坏"), CancellationToken.None));
    }

    [Fact]
    public void EmptyDatabaseIsDistinctFromRowsWithoutServiceResults()
    {
        Assert.False(_sql.ReadHistoryExport(null,
            _ => Assert.Fail("空库不写表头"), _ => Assert.Fail("空库不写行"), CancellationToken.None));
        _writer.Execute("""
            INSERT INTO History(Time, RawData) VALUES
              ('2026-01-01', NULL), ('2026-01-01', ''), ('2026-01-01', 'null'), ('2026-01-01', '[]')
            """);
        var widths = new List<int>();
        var seen = new List<long>();
        Assert.True(_sql.ReadHistoryExport(null, widths.Add, row =>
        {
            Assert.Empty(row.Data);
            seen.Add(row.Id);
        }, CancellationToken.None));
        Assert.Equal(0, Assert.Single(widths));
        Assert.Equal([1L, 2L, 3L, 4L], seen);
    }

    [Fact]
    public void CancellationDuringExportStopsFurtherRowsAndReleasesSnapshot()
    {
        _writer.Execute("INSERT INTO History(Time) VALUES ('2026-01-01'), ('2026-01-02')");
        using var source = new CancellationTokenSource();
        var count = 0;
        Assert.Throws<OperationCanceledException>(() => _sql.ReadHistoryExport(null, _ => { }, _ =>
        {
            count++;
            source.Cancel();
        }, source.Token));
        Assert.Equal(1, count);
        _writer.Execute("DELETE FROM History");
        Assert.Equal(0, _writer.ExecuteScalar<int>("PRAGMA wal_checkpoint(TRUNCATE)"));
    }
}
