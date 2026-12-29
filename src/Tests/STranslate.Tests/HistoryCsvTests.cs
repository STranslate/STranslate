using Microsoft.Data.Sqlite;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Globalization;
using System.IO;
using System.Text;

namespace STranslate.Tests;

public sealed class HistoryCsvTests : IDisposable
{
    private readonly SqliteConnection _connection = new($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
    private readonly SqlService _sql;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("STranslate-csv-");
    private readonly string _path;

    public HistoryCsvTests()
    {
        _connection.Open();
        _sql = new SqlService(_connection.ConnectionString);
        _sql.InitializeDB();
        _path = Path.Combine(_directory.FullName, "历史.csv");
    }

    public void Dispose()
    {
        _connection.Dispose();
        _directory.Delete(recursive: true);
    }

    private static string Language(string? code) => code switch
    {
        "Auto" => "自动",
        "English" => "英语",
        "ChineseSimplified" => "中文",
        _ => code ?? ""
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileAndStringMatchLegacyCsvWithAndWithoutRequestDetails(bool details)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var time = new DateTime(2026, 12, 25, 1, 2, 3).AddTicks(1234567);
        await _sql.InsertOrUpdateDataAsync(new HistoryModel
        {
            Time = time, SourceLang = "Auto", EffectiveSourceLang = "English", TargetLang = "ChineseSimplified",
            SourceText = "a,\"b\"\r\nc",
            Data = [new()
            {
                ServiceDisplayName = "引擎,一",
                TransResult = new() { Text = "甲\"乙" },
                TransBackResult = new() { Text = "back" },
                EffectiveSourceLang = "Japanese", RequestText = "send\nnow"
            }]
        }, 10);
        await _sql.InsertOrUpdateDataAsync(new HistoryModel
        {
            Time = time, SourceLang = "English", TargetLang = "ChineseSimplified", SourceText = "word",
            Data =
            [
                new()
                {
                    TransResult = new() { IsSuccess = false, Text = "错误信息" },
                    PreprocessingFingerprint = "changed"
                },
                new()
                {
                    ServiceDisplayName = "词典",
                    DictResult = new() { ResultType = DictionaryResultType.Success, Text = "word", Sentences = ["a,b"] }
                }
            ]
        }, 10);

        // 手写旧版的列、转义和行尾，避免用同一份格式化逻辑生成预期结果。
        var header = "序号,记录ID,时间,原文语言,目标语言,翻译原文,翻译引擎1,翻译结果1" +
                     (details ? ",实际发送文本1,实际源语言1,实际目标语言1" : "") +
                     ",翻译引擎2,翻译结果2" + (details ? ",实际发送文本2,实际源语言2,实际目标语言2" : "") + "\r\n";
        var first = ",1,2026-12-25 01:02:03.1234567,自动(英语),中文,\"a,\"\"b\"\"\r\nc\",\"引擎,一\",\"甲\"\"乙\r\n回译: back\"" +
                    (details ? ",\"send\nnow\",Japanese,中文,,,,," : ",,") + "\r\n";
        var second = ",2,2026-12-25 01:02:03.1234567,英语,中文,word,Unknown," +
                     (details ? ",,英语,中文" : "") + ",词典,\"词条: word\r\n例句: a,b\"" +
                     (details ? ",word,英语,中文" : "") + "\r\n";
        var full = header + "1" + first + "2" + second;
        Assert.Equal(full, HistoryCsvHelper.BuildCsv(_sql.GetData().ToList(), Language, details));
        Assert.True(await HistoryCsvHelper.ExportAsync(_sql, _path, null, Language, details, default));
        Assert.Equal(Encoding.UTF8.GetBytes("\uFEFF" + full), File.ReadAllBytes(_path));

        Assert.True(await HistoryCsvHelper.ExportAsync(_sql, _path, [2, 1], Language, details, default));
        var selected = header + "1" + second + "2" + first;
        Assert.Equal(Encoding.UTF8.GetBytes("\uFEFF" + selected), File.ReadAllBytes(_path));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task EmptyExportLeavesExistingDestinationUnchanged()
    {
        File.WriteAllText(_path, "original");
        Assert.False(await HistoryCsvHelper.ExportAsync(_sql, _path, null, Language, true, default));
        Assert.Equal("original", File.ReadAllText(_path));
        Assert.Single(_directory.GetFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrFailureWhileWritingPreservesOriginalAndRemovesTemporaryFile(bool cancel)
    {
        File.WriteAllText(_path, "original");
        await _sql.InsertOrUpdateDataAsync(new HistoryModel { SourceText = new string('x', 65536) }, 10);
        await _sql.InsertOrUpdateDataAsync(new HistoryModel { SourceLang = "second", SourceText = "last" }, 10);
        using var stop = new CancellationTokenSource();
        string Resolve(string? code)
        {
            if (code != "second") return Language(code);
            if (!cancel) throw new InvalidOperationException();
            stop.Cancel();
            return Language(code);
        }

        Task Export() => HistoryCsvHelper.ExportAsync(_sql, _path, null, Resolve, true, stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Export);
        else await Assert.ThrowsAsync<InvalidOperationException>(Export);
        Assert.Equal("original", File.ReadAllText(_path));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task FailedReplacementDoesNotTruncateLockedFileOrLeakTemporaryFile()
    {
        File.WriteAllText(_path, "original");
        await _sql.InsertOrUpdateDataAsync(new HistoryModel { SourceText = "first" }, 10);
        using (File.OpenRead(_path))
        {
            var failure = await Record.ExceptionAsync(() =>
                HistoryCsvHelper.ExportAsync(_sql, _path, null, Language, false, default));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        }
        Assert.Equal("original", File.ReadAllText(_path));
        Assert.Single(_directory.GetFiles());
    }
}
