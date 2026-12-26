using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryBaseline;

internal readonly record struct MemorySample(long Timestamp, long WorkingSet, long PrivateWorkingSet,
    long PrivateBytes, long ProcessPeakWorkingSet, long ProcessPeakCommit, uint Handles)
{
    // PROCESS_MEMORY_COUNTERS_EX2。旧系统上不能将缺失的专用工作集当成零。
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged,
            Pagefile, PeakPagefile, PrivateUsage, PrivateWorkingSet;
        public ulong SharedCommit;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref Counters counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessHandleCount(SafeProcessHandle process, out uint count);

    public static MemorySample Read(SafeProcessHandle handle)
    {
        var counters = new Counters { Size = (uint)Marshal.SizeOf<Counters>() };
        if (!K32GetProcessMemoryInfo(handle, ref counters, counters.Size) ||
            !GetProcessHandleCount(handle, out var handles))
            throw new Win32Exception();
        return new(Stopwatch.GetTimestamp(), (long)counters.WorkingSet, (long)counters.PrivateWorkingSet,
            (long)counters.PrivateUsage, (long)counters.PeakWorkingSet, (long)counters.PeakPagefile, handles);
    }
}

internal sealed record Checkpoint(string Name, long Timestamp, MemorySample? Memory,
    long? GcCommitted, long? Allocated, int? LiveWindows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SettingsSnapshot? Settings = null);

internal sealed record Interval(string Name, double Milliseconds, int SampleCount, long? PeakWorkingSet,
    long? PeakPrivateWorkingSet, long? PeakPrivateBytes, long? AllocatedBytes)
{
    public static Interval Between(Checkpoint start, Checkpoint end, IEnumerable<MemorySample> samples)
    {
        var elapsed = Stopwatch.GetElapsedTime(start.Timestamp, end.Timestamp).TotalMilliseconds;
        if (elapsed < 0 || start.Memory.HasValue != end.Memory.HasValue)
            throw new InvalidDataException();
        if (start.Memory == null)
        {
            if (start.Allocated is null || end.Allocated is null || end.Allocated < start.Allocated)
                throw new InvalidDataException();
            return new(end.Name, elapsed, 0, null, null, null, end.Allocated - start.Allocated);
        }

        // 即使操作比采样间隔短，也保留两个同步边界。系统进程峰值不能代替操作峰值。
        var window = samples.Where(s => s.Timestamp > start.Timestamp && s.Timestamp < end.Timestamp)
            .Prepend(start.Memory.Value).Append(end.Memory!.Value).ToArray();
        if (window.Any(s => s.PrivateWorkingSet <= 0 || s.PrivateWorkingSet > s.WorkingSet))
            throw new InvalidDataException();
        return new(end.Name, elapsed, window.Length, window.Max(s => s.WorkingSet),
            window.Max(s => s.PrivateWorkingSet), window.Max(s => s.PrivateBytes), null);
    }
}

internal sealed class ProcessCapture(string mode, string scenario, string output, string? warmup = null, string? snapshotHash = null)
{
    private const int PollMilliseconds = 5;
    internal static readonly TimeSpan CaptureTimeout = TimeSpan.FromMinutes(5);

    public bool Run(ProcessStartInfo start, string samples, string package)
    {
        if (!output.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(output))
            throw new ArgumentException();
        ScenarioReport.CheckArguments(mode, scenario, warmup);
        var hash = BaselineSamples.Verify(samples);
        using var zip = File.OpenRead(package);
        var packageHash = Convert.ToHexString(SHA256.HashData(zip));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var pointsFile = Path.Combine(start.WorkingDirectory, "points.json");
        if (mode is "native" or "va" && File.Exists(Path.ChangeExtension(output, ".pages.json")))
            throw new IOException();
        start.ArgumentList.Add("--scenario");
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(scenario);
        start.ArgumentList.Add(samples);
        if (warmup != null) start.ArgumentList.Add(warmup);
        start.RedirectStandardInput = mode is "trace" or "native" or "va";
        start.Environment["Logging__Console__LogLevel__Default"] = "None";
        var readings = new List<MemorySample>();
        var begin = Stopwatch.GetTimestamp();
        using var child = Process.Start(start)!;
        try
        {
            if (mode is "trace" or "native")
                Trace(child, pointsFile);
            else if (mode == "va")
                WriteScans(WaitForPoints(child, pointsFile));
            while (!child.WaitForExit(mode == "natural" ? PollMilliseconds : 100))
            {
                if (Stopwatch.GetElapsedTime(begin) > CaptureTimeout) throw new TimeoutException();
                if (mode != "natural") continue;
                try { readings.Add(MemorySample.Read(child.SafeHandle)); }
                catch (Win32Exception) when (child.HasExited) { break; }
            }
            if (child.ExitCode != 0) return false;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                child.WaitForExit();
            }
        }

        var points = JsonSerializer.Deserialize<Checkpoint[]>(File.ReadAllText(pointsFile))!;
        if (hash != BaselineSamples.Verify(samples))
            throw new InvalidDataException();
        var intervals = points.Zip(points.Skip(1), (a, b) => Interval.Between(a, b, readings)).ToArray();
        var report = new ScenarioReport(mode, scenario, child.Id, hash, packageHash, Stopwatch.Frequency,
            mode == "natural" ? PollMilliseconds : 0,
            Stopwatch.GetElapsedTime(begin, points.Single(p => p.Name == "tray").Timestamp).TotalMilliseconds,
            points, intervals, warmup, snapshotHash);
        report.Validate();
        using var file = new FileStream(output, FileMode.CreateNew);
        JsonSerializer.Serialize(file, report, new JsonSerializerOptions { WriteIndented = true });
        return true;
    }

    // 只对本轮进程查询驻留页。父进程完成本次扫描并删除信号后，场景才能继续。
    private List<ResidentPages.Snapshot> WaitForPoints(Process target, string pointsFile)
    {
        var ready = Path.Combine(Path.GetDirectoryName(pointsFile)!, "scan.ready");
        var scans = new List<ResidentPages.Snapshot>();
        var wait = Stopwatch.StartNew();
        while (!File.Exists(pointsFile))
        {
            if (target.WaitForExit(mode == "trace" ? 50 : 10) && !File.Exists(pointsFile))
                throw new InvalidOperationException();
            if (wait.Elapsed > CaptureTimeout) throw new TimeoutException();
            if (mode == "trace" || !File.Exists(ready)) continue;
            var name = File.ReadAllText(ready);
            if (!ScenarioRun.NeedsPageScan(name)) throw new InvalidDataException();
            scans.Add(ResidentPages.Capture(target, name));
            File.Delete(ready);
            target.StandardInput.WriteLine("continue");
        }
        return scans;
    }

    private void WriteScans(List<ResidentPages.Snapshot> scans)
    {
        using var stream = new FileStream(Path.ChangeExtension(output, ".pages.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(stream, scans);
    }

    // 只有显式 trace / native 模式生成完整转储。会话只跟踪本轮子进程。
    private void Trace(Process child, string pointsFile)
    {
        var trace = Path.ChangeExtension(output, ".etl");
        var dump = Path.ChangeExtension(output, ".dmp");
        List<ResidentPages.Snapshot> scans;
        if (File.Exists(trace) || File.Exists(dump)) throw new IOException();
        var session = $"STranslate-{Guid.NewGuid():N}";
        RunTool("xperf", "-start", session, "-heap", "-Pids", child.Id.ToString(),
            "-stackwalk", "HeapAlloc+HeapRealloc", "-BufferSize", "256", "-MinBuffers", "128", "-f", trace);
        try
        {
            child.StandardInput.WriteLine("start");
            scans = WaitForPoints(child, pointsFile);
        }
        finally
        {
            RunTool("xperf", "-stop", session);
        }
        // 子进程结束后会移除隔离目录。完整转储保留映射的程序集，便于离线解析引用链和模块地址。
        RunTool("dotnet-dump", "collect", "--type", "Full", "--process-id", child.Id.ToString(), "--output", dump);
        child.StandardInput.WriteLine("done");
        if (mode == "native") WriteScans(scans);
    }

    private static void RunTool(string command, params string[] args)
    {
        var start = new ProcessStartInfo(command);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (command == "dotnet-dump") start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
        using var tool = Process.Start(start)!;
        if (!tool.WaitForExit(120000))
        {
            tool.Kill();
            throw new TimeoutException();
        }
        if (tool.ExitCode != 0) throw new InvalidOperationException();
    }
}
