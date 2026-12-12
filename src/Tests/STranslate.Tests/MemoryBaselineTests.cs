using MemoryBaseline;
using Microsoft.Data.Sqlite;
using STranslate.Plugin.Translate.OpenAI;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class MemoryBaselineTests
{
    [Fact]
    public void SummaryRequiresCompleteRunsAndUsesMedianAndRange()
    {
        Assert.Equal(new TimingSummary(2, 3, 97), TimingSummary.From([97, 2, 3]));
        Assert.Equal(new TimingSummary(2, 4, 97), TimingSummary.From([97, 3, 5, 2]));
        Assert.Throws<InvalidDataException>(() => TimingSummary.From([1, 2]));
        Assert.Throws<InvalidDataException>(() => TimingSummary.From([1, 2, double.NaN]));
    }

    [Fact]
    public void SampleSetIsRepeatableAndRejectsChanges()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var first = Path.Combine(root.FullName, "first");
            var second = Path.Combine(root.FullName, "second");
            WpfUiCollection.Run(() =>
            {
                BaselineSamples.Create(first);
                BaselineSamples.Create(second);
                foreach (var (file, width) in new[] { ("ocr-1080p.png", 1920), ("ocr-4k.png", 3840) })
                {
                    using var stream = File.OpenRead(Path.Combine(first, file));
                    var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    Assert.Equal((width, width * 9 / 16, 32), (frame.PixelWidth, frame.PixelHeight, frame.Format.BitsPerPixel));
                }
            });
            Assert.Equal(BaselineSamples.Verify(first), BaselineSamples.Verify(second));
            Assert.Throws<InvalidOperationException>(() => BaselineSamples.Create(first));
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(first, "history.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT COUNT(DISTINCT SourceText), SUM(json_array_length(RawData)),
                    SUM(SourceText LIKE '%river%'), SUM(SourceText = @input),
                    (SELECT COUNT(*) FROM History WHERE Time = (SELECT MAX(Time) FROM History))
                FROM History
                """;
            command.Parameters.AddWithValue("@input", File.ReadAllText(Path.Combine(first, "translation.txt")));
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal([2354, 12396, 235, 0, 32], Enumerable.Range(0, 5).Select(reader.GetInt32).ToArray());
            File.AppendAllText(Path.Combine(second, "translation.txt"), "!");
            Assert.Throws<InvalidDataException>(() => BaselineSamples.Verify(second));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StreamReplaysIdenticallyAndRejectsUnrelatedRequests()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            WpfUiCollection.Run(() => BaselineSamples.Create(directory.FullName));
            using var client = new ReplayClientFactory(directory.FullName).CreateClient("sample");
            for (var i = 0; i < 2; i++)
            {
                using var response = await client.PostAsync("https://replay.invalid/chat", null);
                var lines = (await response.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal("data: [DONE]", lines[^1]);
                Assert.Equal(1025, lines.Length);
                var text = string.Concat(lines[..^1].Select(line =>
                    OpenAIProtocol.ParseStreamLine(OpenAIApiMode.ChatCompletions, line).TextDelta));
                Assert.Equal(4096, text.Length);
                Assert.Equal(BaselineSamples.Reply, text);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsync("https://other.invalid/", null));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
