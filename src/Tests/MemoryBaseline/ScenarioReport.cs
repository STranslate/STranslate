using System.IO;
using System.Text.Json;

namespace MemoryBaseline;

internal sealed record ScenarioReport(string Mode, string Scenario, int Pid, string SampleHash, string PackageHash,
    long ClockFrequency, int PollMilliseconds, double LaunchToTrayMs, Checkpoint[] Points, Interval[] Intervals)
{
    private const double MiB = 1024 * 1024;

    public static ScenarioReport Read(string path) =>
        JsonSerializer.Deserialize<ScenarioReport>(File.ReadAllText(path), JsonSerializerOptions.Web)
        ?? throw new InvalidDataException();

    public static void CheckArguments(string mode, string scenario)
    {
        if (mode is not ("natural" or "diagnostic" or "trace") ||
            scenario is not ("A" or "B" or "BOnline" or "C" or "D" or "E1080" or "E4K"))
            throw new ArgumentException();
    }

    public void Validate()
    {
        CheckArguments(Mode, Scenario);
        var natural = Mode == "natural";
        if (Points.Length < 2 || Points[0].Name != "start" || ClockFrequency <= 0 ||
            !Points.Skip(1).Select(p => p.Name).SequenceEqual(Intervals.Select(i => i.Name)) ||
            Points.Any(p => p.Memory.HasValue != natural || p.Allocated.HasValue == natural || p.GcCommitted.HasValue == natural) ||
            Intervals.Any(i => i.AllocatedBytes.HasValue == natural || i.PeakPrivateWorkingSet.HasValue != natural) ||
            Points.Any(p => p.Name == "afterGc") == natural)
            throw new InvalidDataException();

        var boundary = Array.FindIndex(Points, p => p.Name == "idle60");
        if (boundary < 1 || Points[boundary].Timestamp - Points[boundary - 1].Timestamp < 60 * ClockFrequency)
            throw new InvalidDataException();
    }

    public static Dictionary<string, TimingSummary> Summarize(ScenarioReport[] runs)
    {
        // 同一份报告的副本不能充当多次独立启动，也不能混用诊断进程和自然进程。
        if (runs.Length < 3) throw new InvalidDataException();
        foreach (var run in runs) run.Validate();
        if (runs.Select(r => (r.Pid, r.Points[0].Timestamp)).Distinct().Count() != runs.Length ||
            runs.Select(r => (r.Mode, r.Scenario, r.PackageHash, r.SampleHash)).Distinct().Count() != 1 ||
            runs.Any(r => !r.Points.Select(p => p.Name).SequenceEqual(runs[0].Points.Select(p => p.Name))))
            throw new InvalidDataException();

        var values = runs.Select(r => r.Metrics()).ToArray();
        return values[0].Keys.ToDictionary(key => key, key => TimingSummary.From(values.Select(v => v[key])));
    }

    private Dictionary<string, double> Metrics()
    {
        var values = new Dictionary<string, double>();
        var start = Scenario switch { "A" => "start", "B" or "BOnline" => "show", _ => "tray" };
        var first = Array.FindIndex(Points, p => p.Name == start);
        var last = Array.FindIndex(Points, p => p.Name == "idle60") - 1;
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
