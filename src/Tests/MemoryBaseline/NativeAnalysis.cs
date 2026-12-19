using System.IO;

namespace MemoryBaseline;

// 两次独立录制的堆请求和虚拟提交可能覆盖同一批内存，分别核对本进程的驻留区间。
internal static class NativeAnalysis
{
    public static void Analyze(string path, TextWriter output, string? systemTrace = null)
    {
        var report = ScenarioReport.Read(path);
        CheckInput(report.Mode, systemTrace);
        var pages = new PageAttribution(path, report);
        output.WriteLine($"采集\t{report.Mode}\t{report.Scenario}\t{report.Pid}\t{report.ClockFrequency}");
        foreach (var point in report.Points)
            output.WriteLine($"时点\t{point.Name}\t{point.Timestamp - report.Points[0].Timestamp}");

        if (systemTrace == null)
            HeapLifetime.Analyze(path, output, pages.Add);
        else
            WprVirtualMemory.Analyze(path, systemTrace, output, pages.Add);
        pages.Print(output);
    }

    internal static void CheckInput(string mode, string? systemTrace)
    {
        if (mode is not ("native" or "va") || (mode == "va" && systemTrace == null) ||
            (systemTrace != null && !systemTrace.EndsWith(".etl", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
    }
}
