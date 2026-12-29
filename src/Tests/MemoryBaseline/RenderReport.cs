using System.IO;
using System.Text.Json;

namespace MemoryBaseline;

internal sealed record RenderPoint(string Name, long Timestamp, long WorkingSet, long PrivateWorkingSet,
    long PrivateBytes, long? WriteCombine, double CpuMs, int LiveWindows);

internal sealed record RenderReport(string Renderer, string Scenario, int Pid, string SampleHash, string PackageHash,
    long Frequency, int Tier, double Dpi, RenderPoint[] Points, InteractionStats? Interaction)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // 防止缺失的 CPU、帧数或存活数被当成实测零值。
        RespectRequiredConstructorParameters = true
    };

    // 子进程只知道采样结果，便携包和样本指纹由父进程核验后填入。
    internal static RenderReport ReadChild(string path) =>
        JsonSerializer.Deserialize<RenderReport>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException();

    public static RenderReport Read(string path)
    {
        var report = ReadChild(path);
        report.Validate();
        return report;
    }

    public void Validate()
    {
        string[] expected = Scenario switch
        {
            "C20" => ["tray", "settings1", "settings5", "settings10", "settings20", "idle60", "afterGc"],
            "C50" => ["tray", "settings1", "settings5", "settings10", "settings20",
                "settings30", "settings40", "settings50", "idle60", "afterGc"],
            "E1080" or "E4K" => ["tray", "imageReady", "ocr", "imageTranslated", "retryOcr", "retried", "pinOnly", "closed", "idle60"],
            _ => throw new InvalidDataException("未知渲染场景。")
        };
        var settings = Scenario is "C20" or "C50";
        if (Renderer is not ("default" or "software") || Pid <= 0 || Frequency <= 0 || Tier < 0 ||
            !double.IsFinite(Dpi) || Dpi <= 0 || string.IsNullOrWhiteSpace(SampleHash) || string.IsNullOrWhiteSpace(PackageHash) ||
            Points == null || !Points.Select(p => p?.Name).SequenceEqual(expected) || settings != (Interaction != null))
            throw new InvalidDataException("渲染报告缺少环境、时点或交互数据。");

        for (var i = 0; i < Points.Length; i++)
        {
            var p = Points[i];
            var maxClosed = p.Name switch
            {
                "idle60" or "afterGc" when settings => Scenario == "C20" ? 20 : 50,
                "pinOnly" => 1,
                "closed" or "idle60" => 2,
                _ when p.Name.StartsWith("settings", StringComparison.Ordinal) => int.Parse(p.Name.AsSpan("settings".Length)),
                _ => 0
            };
            if (p.Timestamp < 0 || p.WorkingSet <= 0 || p.PrivateWorkingSet <= 0 || p.PrivateWorkingSet > p.WorkingSet ||
                p.PrivateBytes <= 0 || p.WriteCombine.HasValue != settings || p.WriteCombine < 0 || p.LiveWindows < 0 ||
                p.LiveWindows > maxClosed || !double.IsFinite(p.CpuMs) || p.CpuMs < 0 ||
                i > 0 && (p.Timestamp <= Points[i - 1].Timestamp || p.CpuMs < Points[i - 1].CpuMs))
                throw new InvalidDataException($"渲染采样无效 {p.Name}。");
        }

        var idle = settings ? Points.Length - 2 : Points.Length - 1;
        if (Points[idle].Timestamp - Points[idle - 1].Timestamp < 60m * Frequency)
            throw new InvalidDataException("窗口关闭后未等满 60 秒。");
        if (Interaction is not { } stats) return;
        double[] metrics = [stats.ScrollMs, stats.ScrollCpuMs, stats.ScrollMaxGapMs, stats.ScrollDistance,
            stats.AnimationMs, stats.AnimationCpuMs, stats.AnimationMaxGapMs];
        if (metrics.Any(v => !double.IsFinite(v) || v < 0) || stats.ScrollMs == 0 || stats.AnimationMs == 0 ||
            stats.ScrollDistance == 0 || stats.ScrollFrames < RenderInteraction.ScrollSteps * 2 || stats.AnimationFrames < 2 ||
            stats.ScrollMaxGapMs > stats.ScrollMs || stats.AnimationMaxGapMs > stats.AnimationMs)
            throw new InvalidDataException("滚动或动画采样无效。");
    }

    public static void Summarize(RenderReport[] runs, TextWriter output)
    {
        foreach (var run in runs) run.Validate();
        if (runs.Length < 3 || runs.Select(r => (r.Pid, r.Points[0].Timestamp)).Distinct().Count() != runs.Length ||
            runs.Select(r => (r.Renderer, r.Scenario, r.SampleHash, r.PackageHash, r.Tier, r.Dpi)).Distinct().Count() != 1)
            throw new InvalidDataException("需要同一渲染模式、场景、样本、包、Tier 和 DPI 的至少三次独立测量。");

        var first = runs[0];
        output.WriteLine($"{first.Renderer} {first.Scenario} | Tier {first.Tier} | DPI {first.Dpi} | {runs.Length} 轮");
        var values = runs.Select(r => r.Metrics()).ToArray();
        foreach (var name in values[0].Keys)
            output.WriteLine($"{name} | {TimingSummary.From(values.Select(v => v[name]))}");
    }

    private Dictionary<string, double> Metrics()
    {
        const double MiB = 1024 * 1024;
        var values = new Dictionary<string, double>();
        void Interval(string name, RenderPoint start, RenderPoint end)
        {
            values[$"{name} 耗时 ms"] = (end.Timestamp - start.Timestamp) * 1000d / Frequency;
            values[$"{name} CPU ms"] = end.CpuMs - start.CpuMs;
        }

        // 先在同一次启动内相减。操作不包含末尾的空闲和诊断回收。
        Interval("操作", Points[0], Interaction == null ? Points[^2] : Points[^3]);
        for (var i = 0; i < Points.Length; i++)
        {
            var p = Points[i];
            values[$"{p.Name} WS MiB"] = p.WorkingSet / MiB;
            values[$"{p.Name} PrivateWS MiB"] = p.PrivateWorkingSet / MiB;
            values[$"{p.Name} PrivateBytes MiB"] = p.PrivateBytes / MiB;
            if (p.WriteCombine is long wc) values[$"{p.Name} WriteCombine MiB"] = wc / MiB;
            values[$"{p.Name} 累计 CPU ms"] = p.CpuMs;
            values[$"{p.Name} 存活窗口"] = p.LiveWindows;
            if (i > 0) Interval($"{Points[i - 1].Name}→{p.Name}", Points[i - 1], p);
        }

        if (Interaction is { } stats)
        {
            values["滚动耗时 ms"] = stats.ScrollMs;
            values["滚动 CPU ms"] = stats.ScrollCpuMs;
            values["滚动帧数"] = stats.ScrollFrames;
            values["滚动最大帧间隔 ms"] = stats.ScrollMaxGapMs;
            values["滚动距离"] = stats.ScrollDistance;
            values["动画耗时 ms"] = stats.AnimationMs;
            values["动画 CPU ms"] = stats.AnimationCpuMs;
            values["动画帧数"] = stats.AnimationFrames;
            values["动画最大帧间隔 ms"] = stats.AnimationMaxGapMs;
        }
        else
        {
            Interval("首次图片翻译", Points[1], Points[3]);
            Interval("重试图片翻译", Points[3], Points[5]);
        }
        return values;
    }
}
