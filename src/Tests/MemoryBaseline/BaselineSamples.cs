using Dapper;
using Microsoft.Data.Sqlite;
using STranslate.Core;
using STranslate.Plugin;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MemoryBaseline;

internal static class BaselineSamples
{
    internal const int Rows = 2354;
    internal const int Results = 12396;
    internal const string Query = "river";
    internal const string Input = "At 07:30, the first train crossed the river. The next stop is Central Station.";
    internal const string Database = "history.db";
    internal const string Source = "translation.txt";
    internal const string Stream = "response.sse";
    internal const string FullHd = "ocr-1080p.png";
    internal const string UltraHd = "ocr-4k.png";
    private const string Manifest = "SHA256SUMS";

    // 每行 16 字符，分片序号可检测丢失、重复和乱序。
    internal static string Reply => string.Concat(Enumerable.Range(0, 256)
        .Select(i => FormattableString.Invariant($"第{i:D3}段：列车准时抵达车站。\n")));

    internal static void Create(string directory)
    {
        Directory.CreateDirectory(directory);
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new InvalidOperationException("样本目录必须为空。");

        CreateHistory(Path.Combine(directory, Database));
        File.WriteAllText(Path.Combine(directory, Source), Input);
        using (var writer = File.CreateText(Path.Combine(directory, Stream)))
        {
            var reply = Reply;
            for (var i = 0; i < reply.Length; i += 4)
            {
                var chunk = new { choices = new[] { new { delta = new { content = reply.Substring(i, 4) } } } };
                writer.Write($"data: {JsonSerializer.Serialize(chunk)}\n\n");
            }
            writer.Write("data: [DONE]\n\n");
        }
        DrawTimetable(Path.Combine(directory, FullHd), 1);
        DrawTimetable(Path.Combine(directory, UltraHd), 2);
        File.WriteAllText(Path.Combine(directory, Manifest), Checksums(directory));
    }

    internal static string Verify(string directory)
    {
        var checksums = Checksums(directory);
        if (checksums != File.ReadAllText(Path.Combine(directory, Manifest)))
            throw new InvalidDataException("样本校验失败。");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(checksums)));
    }

    private static string Checksums(string directory)
    {
        var hashes = new StringBuilder();
        foreach (var name in new[] { Database, Source, Stream, FullHd, UltraHd })
        {
            using var file = File.OpenRead(Path.Combine(directory, name));
            hashes.Append(Convert.ToHexString(SHA256.HashData(file))).Append("  ").Append(name).Append('\n');
        }
        return hashes.ToString();
    }

    internal static JsonSerializerOptions CreateHistoryJsonOptions() => new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static void CreateHistory(string path)
    {
        // 从空库生成，绝不复制个人数据库的页面、服务标识或正文。固定旧版表结构以便跨版本复测。
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var transaction = db.BeginTransaction();
        db.Execute("""
            CREATE TABLE History (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Time TEXT NOT NULL,
                SourceLang TEXT, TargetLang TEXT, EffectiveSourceLang TEXT, EffectiveTargetLang TEXT,
                SourceText TEXT, RawData TEXT, Favorite INTEGER, Remark TEXT)
            """, transaction: transaction);

        // 按原库的结果数分布调整到固定规模。下标 0 至 11 分别代表一行有 1 至 12 个服务结果。
        int[] frequencies = [6, 9, 316, 404, 639, 567, 211, 127, 52, 9, 8, 6];
        var widths = frequencies.SelectMany((count, i) => Enumerable.Repeat(i + 1, count)).ToArray();
        if (widths.Length != Rows || widths.Sum() != Results) throw new InvalidDataException();
        var json = CreateHistoryJsonOptions();
        for (var id = 1; id <= Rows; id++)
        {
            // 37 与行数互质，打散宽度。每 32 条共用时间戳，跨越 20 条的分页边界。
            var count = widths[id * 37 % Rows];
            var length = (id * 53 % 100) switch { < 22 => 5, < 49 => 17, < 79 => 69, < 98 => 205, _ => 964 };
            var source = id % 10 == 0 ? $"{id} {Query}, \"East\"\r\nPlatform 2" :
                id.ToString("D4", CultureInfo.InvariantCulture) + Repeat(" The train is on time.", length - 4);
            var data = Enumerable.Range(1, count).Select(index => Result(id, index, source));
            db.Execute("""
                INSERT INTO History VALUES (@id, @time, 'Auto', 'ChineseSimplified', 'English',
                    'ChineseSimplified', @source, @raw, @favorite, '')
                """, new
            {
                id, time = new DateTime(2026, 1, 1).AddSeconds(-((Rows - id) / 32)),
                source, raw = JsonSerializer.Serialize(data, json), favorite = id % 17 == 0
            }, transaction);
        }
        transaction.Commit();
    }

    private static HistoryData Result(int id, int index, string source)
    {
        var data = new HistoryData
        {
            PluginID = index.ToString("x32"), ServiceID = (index + 100).ToString("x32"),
            ServiceDisplayName = id % 2 == 0 ? $"样本服务 {index}" : null
        };
        if (index == 1)
        {
            data.DictResult = new DictionaryResult { Text = "train", ResultType = DictionaryResultType.Success,
                DictMeans = [new DictMean { PartOfSpeech = "n.", Means = ["列车", "火车"] }] };
            return data;
        }

        var text = Repeat($"列车{index}即将进站。", Math.Max(4, source.Length * 3 / 4));
        data.TransResult = new TranslateResult { Text = text };
        if (index == 2 && id % 60 == 0)
        {
            data.TransBackResult = new TranslateResult { Text = source };
            data.BackTranslationSourceText = text;
        }
        if (id % 20 == 0)
        {
            data.RequestText = source.Replace("East", "West");
            data.EffectiveSourceLang = "English";
            data.EffectiveTargetLang = "ChineseSimplified";
        }
        return data;
    }

    private static string Repeat(string text, int length) =>
        string.Concat(Enumerable.Repeat(text, (length + text.Length - 1) / text.Length))[..length];

    private static void DrawTimetable(string path, int scale)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 1920, 1080));
            var font = new Typeface("Microsoft YaHei UI");
            void Draw(string text, int x, int y, int size = 40) => dc.DrawText(
                new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    font, size, Brushes.Black, 1), new Point(x, y));
            Draw("Central Station   中央车站", 100, 72, 64);
            Draw(Input, 100, 204, 36);
            Draw("Departure", 100, 340);
            Draw("Destination", 580, 340);
            Draw("Platform", 1440, 340);
            string[] stops = ["Riverside 河畔", "East Park 东园", "North Gate 北门", "West Lake 西湖", "Airport 机场"];
            for (var i = 0; i < stops.Length; i++)
            {
                var y = 450 + 110 * i;
                Draw($"08:{i * 10:D2}", 100, y);
                Draw(stops[i], 580, y);
                Draw($"{i + 1}A", 1440, y);
            }
            dc.Pop();
        }
        var bitmap = new RenderTargetBitmap(1920 * scale, 1080 * scale, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
