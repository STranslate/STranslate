using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows.Media.Imaging;

namespace MemoryBaseline;

internal readonly record struct TimingSummary(double Min, double Median, double Max)
{
    public static TimingSummary From(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length < 3 || sorted.Any(x => x < 0 || !double.IsFinite(x)))
            throw new InvalidDataException("缺少有效的独立测量。");
        var middle = sorted.Length / 2;
        var median = sorted.Length % 2 == 0 ? (sorted[middle - 1] + sorted[middle]) / 2 : sorted[middle];
        return new TimingSummary(sorted[0], median, sorted[^1]);
    }

    public override string ToString() => $"{Median:F2} ({Min:F2}–{Max:F2})";
}

internal static class SampleRun
{
    // 只计固定操作本身。解包、验证、创建服务和拷贝样本不计入各项耗时。
    internal static Dictionary<string, double> Measure(string directory, PluginManager plugins)
    {
        var timings = new Dictionary<string, double>();
        T Time<T>(string name, Func<T> operation)
        {
            var start = Stopwatch.GetTimestamp();
            var result = operation();
            timings.Add(name, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return result;
        }

        var input = File.ReadAllText(Path.Combine(directory, BaselineSamples.Source));
        if (input != BaselineSamples.Input) throw new InvalidDataException();
        var request = new TranslateRequest(input, LangEnum.English, LangEnum.ChineseSimplified)
        {
            Prompt = new SharedPrompt("sample", "回放", PromptKind.Text, [new PromptMessage("user", "$content")])
        };
        foreach (var name in new[] { "OpenAI", "BigModel" })
        {
            // 另建临时实例，强制使用测试参数，不使用现有服务的地址、密钥或提示词。
            var metadata = plugins.AllPluginMetaDatas.Single(p => p.IsPrePlugin &&
                p.AssemblyName == $"STranslate.Plugin.Translate.{name}");
            Directory.CreateDirectory(metadata.PluginSettingsDirectoryPath);
            var id = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(metadata.PluginSettingsDirectoryPath, id + ".json"),
                """{"Url":"https://replay.invalid/","ApiKey":"sample.offline"}""");
            using var context = new PluginContext(metadata, id);
            using var plugin = (ITranslatePlugin)metadata.CreatePluginService();
            plugin.Init(context);
            var result = new TranslateResult();
            Time($"{name} 回放", () =>
            {
                plugin.TranslateAsync(request, result).GetAwaiter().GetResult();
                return result.Text;
            });
            if (!result.IsSuccess || result.Text != BaselineSamples.Reply) throw new InvalidDataException();
        }

        File.Copy(Path.Combine(directory, BaselineSamples.Database), Path.Combine(DataLocation.CacheDirectory, "history.db"));
        var sql = new SqlService();
        sql.InitializeDB();
        var matches = Time("历史搜索", () => sql.GetDataAsync(BaselineSamples.Query).GetAwaiter().GetResult()!.ToList());
        if (matches.Count != BaselineSamples.Rows / 10) throw new InvalidDataException();
        var byId = matches.ToDictionary(x => x.Id);
        HistoryModel[] selected = [byId[2350], byId[2340], byId[2330]];
        Time("选中项 CSV", () => HistoryCsvHelper.BuildCsv(selected, s => s ?? "", true));
        var rows = Time("全库读取", () => sql.GetData().ToList());
        if (rows.Count != BaselineSamples.Rows || rows.Sum(x => x.Data.Count) != BaselineSamples.Results ||
            rows.Any(x => x.SourceText == input)) throw new InvalidDataException();
        Time("全库 CSV", () => HistoryCsvHelper.BuildCsv(rows, s => s ?? "", true));

        foreach (var (name, scale) in new[] { (BaselineSamples.FullHd, 1), (BaselineSamples.UltraHd, 2) })
        {
            using var file = File.OpenRead(Path.Combine(directory, name));
            var frame = Time($"解码 {name}", () => BitmapDecoder.Create(file,
                BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0]);
            if (frame.PixelWidth != 1920 * scale || frame.PixelHeight != 1080 * scale || frame.Format.BitsPerPixel != 32)
                throw new InvalidDataException();
        }
        return timings;
    }
}

// 实际走宿主 HttpService 的逐行读取逻辑，终端处理器只返回本地 SSE 字节，不建立网络连接。
internal sealed class ReplayClientFactory(string directory) : IHttpClientFactory
{
    private readonly byte[] _response = File.ReadAllBytes(Path.Combine(directory, BaselineSamples.Stream));

    public HttpClient CreateClient(string name) => new(new Handler(_response));

    private sealed class Handler(byte[] response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Method != HttpMethod.Post || request.RequestUri?.Host != "replay.invalid")
                throw new InvalidOperationException();
            var content = new ByteArrayContent(response);
            content.Headers.ContentType = new("text/event-stream") { CharSet = Encoding.UTF8.WebName };
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }
}
