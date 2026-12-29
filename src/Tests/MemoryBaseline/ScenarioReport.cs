using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryBaseline;

internal sealed record ScenarioReport(string Mode, string Scenario, int Pid, string SampleHash, string PackageHash,
    long ClockFrequency, int PollMilliseconds, double LaunchToTrayMs, Checkpoint[] Points, Interval[] Intervals,
    string? Warmup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SnapshotHash = null)
{
    private const double MiB = 1024 * 1024;

    public static ScenarioReport Read(string path) =>
        JsonSerializer.Deserialize<ScenarioReport>(File.ReadAllText(path), JsonSerializerOptions.Web)
        ?? throw new InvalidDataException();

    internal static bool IsIdleScenario(string scenario) => scenario is "IdleB" or "IdleC" or "Idle4K";

    public static void CheckArguments(string mode, string scenario, string? warmup = null)
    {
        if (mode is "native" or "va")
        {
            if (warmup != null || scenario is not ("A" or "B" or "C" or "E1080" or "E4K"))
                throw new ArgumentException();
            return;
        }
        if (warmup != null && (scenario is not ("A" or "B") || warmup is not ("full" or "minimal" or "deferred")))
            throw new ArgumentException();
        var supported = scenario is "A" or "B" or "BOnline" or "C" or "D" or "E1080" or "E4K" ||
            mode == "natural" && IsIdleScenario(scenario) ||
            mode != "natural" && SettingsLifetime.IsSettings(scenario);
        if (mode is not ("natural" or "diagnostic" or "trace") || !supported)
            throw new ArgumentException();
    }

    public void Validate()
    {
        CheckArguments(Mode, Scenario, Warmup);
        var natural = Mode == "natural";
        var native = Mode is "native" or "va";
        if (Points is not { Length: >= 2 } || Intervals is null ||
            Points.Any(p => p is null) || Intervals.Any(i => i is null) ||
            Points[0].Name != "start" || ClockFrequency <= 0 ||
            !Points.Skip(1).Select(p => p.Name).SequenceEqual(Intervals.Select(i => i.Name)) ||
            Points.Any(p => p.Memory.HasValue != natural || p.Allocated.HasValue == natural || p.GcCommitted.HasValue == natural) ||
            Intervals.Any(i => i.AllocatedBytes.HasValue == natural || i.PeakPrivateWorkingSet.HasValue != natural) ||
            Points.Any(p => p.Name == "afterGc") == natural)
            throw new InvalidDataException();

        var boundary = Array.FindIndex(Points, p => p.Name == "idle60");
        var idle = IsIdleScenario(Scenario);
        var start = boundary - (idle ? 2 : 1);
        if (start < 0 || (decimal)Points[boundary].Timestamp - Points[start].Timestamp < 60m * ClockFrequency)
            throw new InvalidDataException();
        if (idle)
        {
            string[] operation = Scenario switch
            {
                "IdleB" => ["show", "firstFrame", "firstText", "translated", "hidden"],
                "IdleC" => ["firstFrame", "closed"],
                "Idle4K" => ["firstFrame", "imageReady", "ocr", "imageTranslated", "retryOcr", "retried", "pinOnly", "closed"],
                _ => throw new InvalidDataException()
            };
            ValidateTimeline(["start", "beforeResources", "resources", "services", "tray", .. operation,
                "idle55", "idle60", "idle70", "secondFrame"]);
            if ((decimal)Points[boundary - 1].Timestamp - Points[start].Timestamp < 55m * ClockFrequency ||
                (decimal)Points[boundary + 1].Timestamp - Points[start].Timestamp < 70m * ClockFrequency)
                throw new InvalidDataException();
        }

        if (native) ValidateNative();
        // 旧版 C 报告仅有窗口计数，仍可单独汇总，但不能用于新的回收验收。
        if (Points.Any(p => p.Settings != null) || (native || Scenario != "C") && SettingsLifetime.IsSettings(Scenario))
            ValidateSettings(boundary);
    }

    private void ValidateNative()
    {
        // 部分时点不触发扫页，仍须核对原生分配区间的完整顺序。
        string[] startup = ["start", "beforeResources", "resources", "services", "mainCreated", "tray"];
        string[] remaining = Scenario switch
        {
            "A" => ["idle60", "afterGc"],
            "B" => ["show", "firstFrame", "firstText", "translated", "hidden", "idle60", "secondFrame", "afterGc"],
            "C" => ["settingsCreated", "settingsFrame",
                .. Enumerable.Range(1, SettingsLifetime.Rounds).Select(i => $"settings{i}"), "idle60", "afterGc"],
            "E1080" or "E4K" => ["captureSample", "imageReady", "ocr", "imageTranslated", "retryOcr",
                "retried", "pinOnly", "closed", "idle60", "afterGc"],
            _ => throw new InvalidDataException()
        };
        ValidateTimeline(startup.Concat(remaining));
    }

    internal void ValidateTimeline(IEnumerable<string> expected)
    {
        if (!Points.Select(p => p.Name).SequenceEqual(expected) || Pid <= 0 ||
            Points[0].Timestamp < 0 || Points[^1].Timestamp == long.MaxValue ||
            !double.IsFinite(LaunchToTrayMs) || LaunchToTrayMs < 0)
            throw new InvalidDataException();

        // 采集机的 Stopwatch 频率可能与分析机不同。原始区间经 TimeSpan 转换最多损失一个计时单位。
        const double toleranceMs = 1d / TimeSpan.TicksPerMillisecond;
        for (var i = 0; i < Intervals.Length; i++)
        {
            var start = Points[i].Timestamp;
            var end = Points[i + 1].Timestamp;
            var interval = Intervals[i];
            if (end <= start || !double.IsFinite(interval.Milliseconds) || interval.Milliseconds < 0 ||
                Math.Abs(interval.Milliseconds - (end - start) * 1000d / ClockFrequency) > toleranceMs)
                throw new InvalidDataException();
        }
    }

    private void ValidateSettings(int boundary)
    {
        var first = boundary - SettingsLifetime.Rounds;
        string[] opening = Mode is "native" or "va" ? ["tray", "settingsCreated", "settingsFrame"] : ["tray"];
        if (Mode == "natural" || !SettingsLifetime.IsSettings(Scenario) || first < opening.Length ||
            !Points.Take(first).TakeLast(opening.Length).Select(p => p.Name).SequenceEqual(opening) ||
            Points.Take(first).Any(p => p.Settings != null) ||
            Points.Length != boundary + 2 || Points[^1].Name != "afterGc")
            throw new InvalidDataException();
        for (var i = first; i < Points.Length; i++)
        {
            var round = Math.Min(i - first + 1, SettingsLifetime.Rounds);
            var point = Points[i];
            if ((i < boundary && point.Name != $"settings{round}") ||
                point.LiveWindows is null or < 0 || point.LiveWindows > round || point.Settings == null)
                throw new InvalidDataException();
            point.Settings.Validate(Scenario, round);
        }
    }

    internal static void ValidateGroup(ScenarioReport[] runs)
    {
        // 同一份报告的副本不能充当多次独立启动，也不能混用诊断进程和自然进程。
        if (runs.Length < 3) throw new InvalidDataException();
        foreach (var run in runs) run.Validate();
        if (runs.Select(r => (r.Pid, r.Points[0].Timestamp)).Distinct().Count() != runs.Length ||
            runs.Select(r => (r.Mode, r.Scenario, r.PackageHash, r.SampleHash, r.Warmup, r.SnapshotHash)).Distinct().Count() != 1 ||
            runs.Any(r => !r.Points.Select(p => (p.Name, p.Settings != null))
                .SequenceEqual(runs[0].Points.Select(p => (p.Name, p.Settings != null)))))
            throw new InvalidDataException();
    }

    public static Dictionary<string, TimingSummary> Summarize(ScenarioReport[] runs)
    {
        ValidateGroup(runs);
        var values = runs.Select(r => r.Metrics()).ToArray();
        return values[0].Keys.ToDictionary(key => key, key => TimingSummary.From(values.Select(v => v[key])));
    }

    private Dictionary<string, double> Metrics()
    {
        var values = new Dictionary<string, double>();
        var start = Scenario switch { "A" => "start", "B" or "BOnline" => "show", _ => "tray" };
        var first = Array.FindIndex(Points, p => p.Name == start);
        var last = Array.FindIndex(Points, p => p.Name == (IsIdleScenario(Scenario) ? "idle55" : "idle60")) - 1;
        if (first < 0 || first >= last) throw new InvalidDataException();
        var operation = Intervals[first..last];
        if (Mode == "natural")
        {
            values["启动到托盘 ms"] = LaunchToTrayMs;
            values["操作耗时 ms"] = operation.Sum(i => i.Milliseconds);
            values["操作峰值 WS MiB"] = operation.Max(i => i.PeakWorkingSet!.Value) / MiB;
            values["操作峰值 PrivateWS MiB"] = operation.Max(i => i.PeakPrivateWorkingSet!.Value) / MiB;
            values["操作峰值 PrivateBytes MiB"] = operation.Max(i => i.PeakPrivateBytes!.Value) / MiB;
            values["进程峰值 WS MiB"] = Points.Max(p => p.Memory!.Value.ProcessPeakWorkingSet) / MiB;
            values["进程峰值 PrivateBytes MiB"] = Points.Max(p => p.Memory!.Value.ProcessPeakCommit) / MiB;
        }
        else
        {
            values["操作分配 MiB"] = operation.Sum(i => i.AllocatedBytes!.Value) / MiB;
        }

        foreach (var point in Points)
        {
            if (point.Memory is { } memory)
            {
                values[$"{point.Name} WS MiB"] = memory.WorkingSet / MiB;
                values[$"{point.Name} PrivateWS MiB"] = memory.PrivateWorkingSet / MiB;
                values[$"{point.Name} PrivateBytes MiB"] = memory.PrivateBytes / MiB;
                values[$"{point.Name} 句柄"] = memory.Handles;
            }
            else
            {
                values[$"{point.Name} GC 提交 MiB"] = point.GcCommitted!.Value / MiB;
                values[$"{point.Name} 累计分配 MiB"] = point.Allocated!.Value / MiB;
            }
            if (point.LiveWindows is { } live) values[$"{point.Name} 已关闭但仍存活的窗口"] = live;
            if (point.Settings is { } settings)
            {
                values[$"{point.Name} 存活页面"] = settings.LivePages;
                values[$"{point.Name} 存活作用域"] = settings.LiveScopes;
                values[$"{point.Name} 存活设置控件"] = settings.LiveControls;
                if (point.Name == "afterGc")
                {
                    values["累计设置页面"] = settings.Pages;
                    values["累计设置控件"] = settings.Controls;
                    values["自动化树遍历次数"] = settings.Walks;
                    values["累计访问自动化节点"] = settings.VisitedPeers;
                }
            }
        }
        foreach (var interval in Intervals)
        {
            if (interval.AllocatedBytes is { } allocated)
                values[$"{interval.Name} 区间分配 MiB"] = allocated / MiB;
            else
            {
                values[$"{interval.Name} 区间耗时 ms"] = interval.Milliseconds;
                values[$"{interval.Name} 区间峰值 PrivateWS MiB"] = interval.PeakPrivateWorkingSet!.Value / MiB;
            }
        }
        return values;
    }
}
