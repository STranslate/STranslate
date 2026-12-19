using MemoryBaseline;
using System.IO;
using System.Text.Json;

namespace STranslate.Tests;

public class RenderReportTests
{
    [Theory]
    [InlineData("C20")]
    [InlineData("C50")]
    [InlineData("E1080")]
    [InlineData("E4K")]
    public void ReadRequiresAllCheckpointsInOrderAndScenarioSpecificData(string scenario)
    {
        var report = Run(scenario);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(report));
            Assert.Equal(report.Points, RenderReport.Read(path).Points);
            var points = report.Points;
            var invalid = report with { Points = [points[0], .. points[2..]] };
            File.WriteAllText(path, JsonSerializer.Serialize(invalid));
            Assert.Throws<InvalidDataException>(() => RenderReport.Read(path));
            var mismatched = report with { Interaction = report.Interaction == null ? Stats : null };
            Assert.Throws<InvalidDataException>(mismatched.Validate);
            var first = points[1];
            points[1] = first with { Name = points[2].Name };
            Assert.Throws<InvalidDataException>(report.Validate);
            points[1] = first with { WriteCombine = first.WriteCombine == null ? 0 : null };
            Assert.Throws<InvalidDataException>(report.Validate);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingCountersAreNotReportedAsMeasuredZeros()
    {
        var path = Path.GetTempFileName();
        try
        {
            var data = JsonSerializer.SerializeToNode(Run("C20"))!;
            data["Points"]![0]!.AsObject().Remove("CpuMs");
            File.WriteAllText(path, data.ToJsonString());
            Assert.Throws<JsonException>(() => RenderReport.ReadChild(path));
            Assert.Throws<JsonException>(() => RenderReport.Read(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("C20")]
    [InlineData("C50")]
    [InlineData("E1080")]
    [InlineData("E4K")]
    public void ChecksRendererSceneIdleTimeAndWindowCounts(string scenario)
    {
        RenderCapture.CheckArguments("software", scenario);
        RenderCapture.CheckArguments("default", scenario);
        Assert.Throws<ArgumentException>(() => RenderCapture.CheckArguments("auto", scenario));
        Assert.Throws<ArgumentException>(() => RenderCapture.CheckArguments("software", "BOnline"));
        var run = Run(scenario);
        var idle = Array.FindIndex(run.Points, p => p.Name == "idle60");
        var point = run.Points[idle];
        run.Points[idle] = point with { Timestamp = point.Timestamp - 1 };
        Assert.Throws<InvalidDataException>(run.Validate);
        run.Points[idle] = point with { LiveWindows = 51 };
        Assert.Throws<InvalidDataException>(run.Validate);
    }

    [Fact]
    public void RejectsShortIdleInvalidInteractionAndRegressingCounters()
    {
        var run = Run("C20");
        Assert.Throws<InvalidDataException>(() => (run with { Frequency = run.Frequency + 1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (run with { Interaction = Stats with { ScrollFrames = 0 } }).Validate());
        Assert.Throws<InvalidDataException>(() => (run with { Interaction = Stats with { AnimationMaxGapMs = 500 } }).Validate());
        Assert.Throws<InvalidDataException>(() => (run with { Interaction = Stats with { AnimationMs = double.NaN } }).Validate());
        var first = run.Points[1];
        run.Points[1] = first with { Timestamp = run.Points[0].Timestamp };
        Assert.Throws<InvalidDataException>(run.Validate);
        run.Points[1] = first with { CpuMs = 0 };
        Assert.Throws<InvalidDataException>(run.Validate);
    }

    [Fact]
    public void SummaryRequiresIndependentRunsUnderMatchingConditions()
    {
        var a = Run("C20");
        var b = a with { Pid = 2 };
        var c = a with { Pid = 3 };
        Assert.Throws<InvalidDataException>(() => RenderReport.Summarize([a, b], TextWriter.Null));
        foreach (var other in new[]
        {
            a, Run("C50", 3), c with { Renderer = "default" }, c with { PackageHash = "other" },
            c with { SampleHash = "other" }, c with { Tier = 1 }, c with { Dpi = 96 }
        })
            Assert.Throws<InvalidDataException>(() => RenderReport.Summarize([a, b, other], TextWriter.Null));
    }

    [Fact]
    public void SummaryUsesPerRunDeltasExcludesIdleAndReportsSurvivingWindows()
    {
        var a = Run("C50", 1, 100, 1);
        var b = Run("C50", 2, 10, 20);
        var c = Run("C50", 3, 0, 2);
        c.Points[^1] = c.Points[^1] with { LiveWindows = 1 };
        using var output = new StringWriter();
        RenderReport.Summarize([a, b, c], output);
        var text = output.ToString();
        Assert.Contains("software C50 | Tier 2", text);
        Assert.Contains($"操作 CPU ms | {new TimingSummary(7, 14, 140)}", text);
        Assert.Contains($"settings50 累计 CPU ms | {new TimingSummary(14, 107, 150)}", text);
        Assert.Contains($"settings50→idle60 CPU ms | {new TimingSummary(1, 2, 20)}", text);
        Assert.Contains($"idle60 WS MiB | {new TimingSummary(4, 4, 4)}", text);
        Assert.Contains($"idle60 PrivateWS MiB | {new TimingSummary(2, 2, 2)}", text);
        Assert.Contains($"idle60 PrivateBytes MiB | {new TimingSummary(3, 3, 3)}", text);
        Assert.Contains($"idle60 WriteCombine MiB | {new TimingSummary(1, 1, 1)}", text);
        Assert.Contains($"afterGc 存活窗口 | {new TimingSummary(0, 0, 1)}", text);
        Assert.Contains($"滚动帧数 | {new TimingSummary(24, 24, 24)}", text);
        Assert.Contains($"动画最大帧间隔 ms | {new TimingSummary(23, 23, 23)}", text);
    }

    [Fact]
    public void ImageSummarySeparatesOcrAndTranslationAndOmitsPageScans()
    {
        using var output = new StringWriter();
        RenderReport.Summarize([Run("E4K"), Run("E4K", 2), Run("E4K", 3)], output);
        var text = output.ToString();
        Assert.Contains($"imageReady→ocr 耗时 ms | {new TimingSummary(200, 200, 200)}", text);
        Assert.Contains($"首次图片翻译 耗时 ms | {new TimingSummary(500, 500, 500)}", text);
        Assert.Contains($"重试图片翻译 耗时 ms | {new TimingSummary(900, 900, 900)}", text);
        Assert.Contains($"操作 耗时 ms | {new TimingSummary(2800, 2800, 2800)}", text);
        Assert.Contains($"closed→idle60 耗时 ms | {new TimingSummary(60000, 60000, 60000)}", text);
        Assert.DoesNotContain("WriteCombine", text);
        Assert.DoesNotContain("滚动", text);
    }

    private static readonly InteractionStats Stats = new(400, 50, 24, 22, 1500, 310, 20, 18, 23);

    private static RenderReport Run(string scenario, int pid = 1, double cpu = 100, double step = 10)
    {
        const long mib = 1024 * 1024;
        var settings = scenario is "C20" or "C50";
        var names = new List<string> { "tray" };
        if (settings)
        {
            names.AddRange(["settings1", "settings5", "settings10", "settings20"]);
            if (scenario == "C50") names.AddRange(["settings30", "settings40", "settings50"]);
            names.AddRange(["idle60", "afterGc"]);
        }
        else names.AddRange(["imageReady", "ocr", "imageTranslated", "retryOcr", "retried", "pinOnly", "closed", "idle60"]);

        var time = 1000L;
        var points = names.Select((name, i) =>
        {
            // 图片各区间耗时不同，能检出首次与重试边界错位。
            time += name == "idle60" ? 120000 : settings ? 1000 : 200 * i;
            return new RenderPoint(name, time, 4 * mib, 2 * mib, 3 * mib, settings ? mib : null, cpu + i * step, 0);
        }).ToArray();
        return new("software", scenario, pid, "sample", "package", 2000, 2, 168, points, settings ? Stats : null);
    }
}
