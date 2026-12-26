using System.IO;

namespace MemoryBaseline;

internal static class ResidencyReview
{
    private const int MiB = 1024 * 1024;

    internal static bool Verify(ScenarioReport[] reports, TextWriter output)
    {
        if (reports.Any(r => r.Mode != "natural" || r.Scenario is not ("A" or "B" or "BOnline") ||
                r.Warmup != null || r.PollMilliseconds <= 0 || string.IsNullOrWhiteSpace(r.PackageHash) ||
                string.IsNullOrWhiteSpace(r.SampleHash) || r.SnapshotHash != null && string.IsNullOrWhiteSpace(r.SnapshotHash)) ||
            reports.Select(r => (r.PackageHash, r.SampleHash, r.SnapshotHash, r.PollMilliseconds)).Distinct().Count() != 1)
            throw new InvalidDataException();

        var tray = reports.Where(r => r.Scenario == "A").ToArray();
        var translation = reports.Where(r => r.Scenario != "A").ToArray();
        ScenarioReport.ValidateGroup(tray);
        ScenarioReport.ValidateGroup(translation);
        if (reports.Select(r => (r.Pid, r.Points[0].Timestamp)).Distinct().Count() != reports.Length)
            throw new InvalidDataException();

        string[] startup = ["start", "beforeResources", "resources", "services", "tray"];
        foreach (var report in reports)
        {
            report.ValidateTimeline(report.Scenario == "A"
                ? [.. startup, "idle60"]
                : [.. startup, "show", "firstFrame", "firstText", "translated", "hidden", "idle60", "secondFrame"]);
            foreach (var point in report.Points)
            {
                var memory = point.Memory!.Value;
                if (memory.Timestamp != point.Timestamp || memory.PrivateWorkingSet <= 0 || memory.PrivateWorkingSet > memory.WorkingSet)
                    throw new InvalidDataException();
            }
        }

        if (reports[0].SnapshotHash == null)
            output.WriteLine("旧报告未记录配置快照指纹，需按采集记录核对。");
        var label = translation[0].Scenario == "B" ? "B 离线回放" : "BOnline 联网热键";
        output.WriteLine("自然运行，按空闲 60 秒的专用工作集中位数判定，括号内为最小值和最大值。");
        var passed = ReviewIdle(tray, "A 托盘", 80 * MiB, output);
        passed &= ReviewIdle(translation, label, 100_000_000, output);
        output.WriteLine($"A 启动到托盘 ms | {TimingSummary.From(tray.Select(r => r.LaunchToTrayMs))}");
        output.WriteLine($"{label} 首次唤起至首帧 ms | {Elapsed("show", "firstFrame")}");
        output.WriteLine($"{label} 再次唤起至首帧 ms | {Elapsed("idle60", "secondFrame")}");
        output.WriteLine($"{label} 首次唤起至首条译文 ms | {Elapsed("show", "firstText")}");
        output.WriteLine($"{label} 输入至首条译文 ms | {Elapsed("firstFrame", "firstText")}");
        output.WriteLine($"{label} 输入至翻译完成 ms | {Elapsed("firstFrame", "translated")}");
        output.WriteLine("仅判定内存目标，响应耗时需另行复核。");
        return passed;

        // 先求同一轮的耗时，再汇总，不能将各段的中位数直接相加。
        TimingSummary Elapsed(string start, string end) => TimingSummary.From(translation.Select(r =>
            (r.Points.Single(p => p.Name == end).Timestamp - r.Points.Single(p => p.Name == start).Timestamp)
            * 1000d / r.ClockFrequency));
    }

    private static bool ReviewIdle(ScenarioReport[] reports, string label, long limit, TextWriter output)
    {
        var bytes = reports.Select(r => r.Points.Single(p => p.Name == "idle60").Memory!.Value.PrivateWorkingSet).ToArray();
        var summary = TimingSummary.From(bytes.Select(value => (double)value));
        var passed = summary.Median <= limit;
        var mib = new TimingSummary(summary.Min / MiB, summary.Median / MiB, summary.Max / MiB);
        output.WriteLine($"{label} 专用工作集 MiB | {mib} | 中位数 {summary.Median} 字节，目标 ≤ {limit} 字节，" +
            $"超标 {bytes.Count(value => value > limit)}/{bytes.Length}，{(passed ? "达标" : "未达标")}");
        return passed;
    }
}
