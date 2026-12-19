using MemoryBaseline;
using System.IO;

namespace STranslate.Tests;

public class NativeAnalysisTests
{
    [Theory]
    [InlineData("native")]
    [InlineData("va")]
    public void NativeMeasurementsUseOnlyIsolatedScenarios(string mode)
    {
        foreach (var scenario in new[] { "A", "B", "C", "E1080", "E4K" })
            ScenarioReport.CheckArguments(mode, scenario);
        Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments(mode, "BOnline"));
        Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments(mode, "B", "minimal"));
    }

    [Fact]
    public void VirtualReportRequiresSystemTraceAndRejectsOtherModes()
    {
        NativeAnalysis.CheckInput("native", null);
        NativeAnalysis.CheckInput("native", "system.etl");
        NativeAnalysis.CheckInput("va", "system.ETL");
        Assert.Throws<InvalidDataException>(() => NativeAnalysis.CheckInput("va", null));
        Assert.Throws<InvalidDataException>(() => NativeAnalysis.CheckInput("va", "report.json"));
        Assert.Throws<InvalidDataException>(() => NativeAnalysis.CheckInput("diagnostic", "system.etl"));
    }

    [Theory]
    [InlineData("A", "beforeResources")]
    [InlineData("B", "firstText")]
    [InlineData("B", "secondFrame")]
    [InlineData("C", "settings7")]
    [InlineData("E1080", "ocr")]
    [InlineData("E4K", "retryOcr")]
    public void RequiresOrderedCheckpointsEvenWhenTheyDoNotTriggerScans(string scenario, string missing)
    {
        foreach (var mode in new[] { "native", "va" })
        {
            var report = MakeReport(mode, scenario);
            report.Validate();
            var incomplete = report.Points.Where(p => p.Name != missing).ToArray();
            Assert.Throws<InvalidDataException>(() =>
                (report with { Points = incomplete, Intervals = Intervals(incomplete) }).Validate());

            var reordered = report.Points.ToArray();
            reordered[1] = reordered[1] with { Name = "resources" };
            reordered[2] = reordered[2] with { Name = "beforeResources" };
            Assert.Throws<InvalidDataException>(() =>
                (report with { Points = reordered, Intervals = Intervals(reordered) }).Validate());
        }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("va")]
    public void SettingsReportsRequireAllRoundsAndCannotFallBackToLegacyCounts(string mode)
    {
        var report = MakeReport(mode, "C");
        report.Validate();
        var legacy = report with { Points = report.Points.Select(p => p with { Settings = null }).ToArray() };
        Assert.Throws<InvalidDataException>(() => legacy.Validate());
        (legacy with { Mode = "diagnostic" }).Validate();

        var index = Array.FindIndex(report.Points, p => p.Name == "settings7");
        var point = report.Points[index];
        foreach (var invalid in new[]
        {
            point with { Settings = null },
            point with { LiveWindows = -1 },
            point with { Settings = point.Settings! with { Selections = 1 } },
            point with { Settings = point.Settings! with { LiveControls = -1 } }
        })
        {
            report.Points[index] = invalid;
            Assert.Throws<InvalidDataException>(() => report.Validate());
        }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("va")]
    public void RejectsNonIncreasingTimesShortIdleAndMismatchedIntervalDurations(string mode)
    {
        var report = MakeReport(mode, "A");
        foreach (var (index, time) in new[]
        {
            (0, -1L),
            (1, report.Points[0].Timestamp),
            (1, report.Points[0].Timestamp - 1),
            (report.Points.Length - 1, long.MaxValue)
        })
        {
            var points = report.Points.ToArray();
            points[index] = points[index] with { Timestamp = time };
            Assert.Throws<InvalidDataException>(() => (report with { Points = points, Intervals = Intervals(points) }).Validate());
        }
        var shortIdle = report.Points.ToArray();
        shortIdle[^2] = shortIdle[^2] with { Timestamp = shortIdle[^2].Timestamp - 1 };
        Assert.Throws<InvalidDataException>(() => (report with { Points = shortIdle, Intervals = Intervals(shortIdle) }).Validate());
        Assert.Throws<InvalidDataException>(() => (report with { ClockFrequency = report.ClockFrequency / 2 }).Validate());
        foreach (var duration in new[] { -1, double.NaN, double.PositiveInfinity, report.Intervals[0].Milliseconds + 1 })
        {
            var intervals = report.Intervals.ToArray();
            intervals[0] = intervals[0] with { Milliseconds = duration };
            Assert.Throws<InvalidDataException>(() => (report with { Intervals = intervals }).Validate());
        }
    }

    // 模拟频率 1000 Hz 的采集机，区间由报告时间戳计算，不依赖运行测试的机器。
    internal static ScenarioReport MakeReport(string mode, string scenario)
    {
        var names = new List<string> { "start", "beforeResources", "resources", "services", "mainCreated", "tray" };
        switch (scenario)
        {
            case "B":
                names.AddRange(["show", "firstFrame", "firstText", "translated", "hidden"]);
                break;
            case "C":
                names.AddRange(["settingsCreated", "settingsFrame"]);
                for (int i = 1; i <= 20; i++) names.Add($"settings{i}");
                break;
            case "E1080":
            case "E4K":
                names.AddRange(["captureSample", "imageReady", "ocr", "imageTranslated", "retryOcr", "retried", "pinOnly", "closed"]);
                break;
        }
        names.Add("idle60");
        if (scenario == "B") names.Add("secondFrame");
        names.Add("afterGc");

        long time = 0;
        int round = 0;
        var points = names.Select(name =>
        {
            time += name == "idle60" ? 60000 : 100;
            if (name == $"settings{round + 1}") round++;
            SettingsSnapshot? counts = round == 0 ? null : new(round, round * 5, 0, 0, round * 2, round * 5, 0, 0, 0);
            return new Checkpoint(name, time, null, 1, 1, counts == null ? null : 0, counts);
        }).ToArray();
        return new(mode, scenario, 1, "sample", "package", 1000, 0, 600, points, Intervals(points));
    }

    private static Interval[] Intervals(Checkpoint[] points) => points.Zip(points.Skip(1), (start, end) =>
        new Interval(end.Name, end.Timestamp - start.Timestamp, 0, null, null, null, 0)).ToArray();
}
