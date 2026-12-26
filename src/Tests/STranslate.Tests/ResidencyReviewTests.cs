using MemoryBaseline;
using System.IO;

namespace STranslate.Tests;

public class ResidencyReviewTests
{
    private const long TrayLimit = 80 * 1024 * 1024;
    private const long TranslationLimit = 100_000_000;

    [Fact]
    public void UsesExactByteMediansAndReportsOutliersAndElapsedTimes()
    {
        var reports = Reports();
        using var output = new StringWriter();
        Assert.True(ResidencyReview.Verify(reports, output));
        var result = output.ToString();
        Assert.Contains("超标 1/3", result);
        Assert.Contains("B 离线回放", result);
        Assert.Contains($"首次唤起至首条译文 ms | {new TimingSummary(75, 75, 75)}", result);
        Assert.Contains($"输入至翻译完成 ms | {new TimingSummary(110, 110, 110)}", result);
        Assert.Contains($"再次唤起至首帧 ms | {new TimingSummary(9, 9, 9)}", result);

        // 各多一轮后，中位数仅超出半个字节，显示到两位小数的 MiB 仍与阈值相同。
        Assert.False(ResidencyReview.Verify([.. reports, Report(7, "A", TrayLimit + 1)], TextWriter.Null));
        Assert.False(ResidencyReview.Verify([.. reports, Report(7, "B", TranslationLimit + 1)], TextWriter.Null));
    }

    [Fact]
    public void AcceptsLegacyReportsTogetherAndIdentifiesOnlineMeasurements()
    {
        var online = Reports().Select(r => r with
        {
            Scenario = r.Scenario == "B" ? "BOnline" : "A",
            SnapshotHash = null
        }).ToArray();
        using var output = new StringWriter();
        Assert.True(ResidencyReview.Verify(online, output));
        Assert.Contains("BOnline 联网热键", output.ToString());
        Assert.Contains("未记录配置快照指纹", output.ToString());
    }

    [Fact]
    public void RejectsMixedConditionsDuplicatesAndIncompleteInputs()
    {
        var runs = Reports();
        static void Reject(ScenarioReport[] reports) =>
            Assert.Throws<InvalidDataException>(() => ResidencyReview.Verify(reports, TextWriter.Null));
        Reject(runs[..^1]);
        Reject([.. runs, runs[^1]]);
        Reject([.. runs, runs[^1] with { Pid = runs[0].Pid }]);
        Reject([.. runs[..^1], runs[^1] with { Scenario = "BOnline" }]);
        Reject(runs.Select(r => r with { Warmup = "full" }).ToArray());
        Reject(runs.Select(r => r with { Mode = "diagnostic" }).ToArray());
        Reject(runs.Select(r => r.Scenario == "B" ? r with { PackageHash = "other" } : r).ToArray());
        Reject(runs.Select(r => r.Scenario == "B" ? r with { SampleHash = "other" } : r).ToArray());
        Reject(runs.Select(r => r.Scenario == "B" ? r with { SnapshotHash = "other" } : r).ToArray());
        Reject(runs.Select(r => r.Scenario == "B" ? r with { SnapshotHash = null } : r).ToArray());
        foreach (var run in runs.Where(r => r.Scenario == "B"))
        {
            run.Points[^1] = run.Points[^1] with { Name = "other" };
            run.Intervals[^1] = run.Intervals[^1] with { Name = "other" };
        }
        Reject(runs);
    }

    private static ScenarioReport[] Reports() =>
    [
        Report(1, "A", TrayLimit + 1), Report(2, "A", TrayLimit - 1), Report(3, "A", TrayLimit),
        Report(4, "B", TranslationLimit), Report(5, "B", TranslationLimit + 1), Report(6, "B", TranslationLimit - 1)
    ];

    private static ScenarioReport Report(int pid, string scenario, long idle)
    {
        List<(string Name, long Time)> marks = [("start", 0), ("beforeResources", 1), ("resources", 2), ("services", 3), ("tray", 4)];
        if (scenario == "A") marks.Add(("idle60", 60004));
        else marks.AddRange([("show", 5), ("firstFrame", 20), ("firstText", 80), ("translated", 130), ("hidden", 140),
            ("idle60", 60140), ("secondFrame", 60149)]);
        var points = marks.Select(m => new Checkpoint(m.Name, m.Time, new MemorySample(m.Time, 200_000_000,
            m.Name == "idle60" ? idle : 1, 180_000_000, 220_000_000, 200_000_000, 10), null, null, null)).ToArray();
        var intervals = points.Zip(points.Skip(1), (a, b) =>
            Interval.Between(a, b, []) with { Milliseconds = b.Timestamp - a.Timestamp }).ToArray();
        return new("natural", scenario, pid, "sample", "package", 1000, 5, 4, points, intervals, SnapshotHash: "snapshot");
    }
}
