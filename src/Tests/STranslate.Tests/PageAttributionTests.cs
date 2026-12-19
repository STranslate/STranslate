using MemoryBaseline;
using System.IO;
using System.Text.Json;
using Scan = MemoryBaseline.ResidentPages.Snapshot;

namespace STranslate.Tests;

public class PageAttributionTests
{
    private const ulong Start = 0x123456780000;
    private static readonly ulong Page = (ulong)Environment.SystemPageSize;

    [Theory]
    [InlineData("native")]
    [InlineData("va")]
    public void CountsResidentBytesOnceAndSeparatesUnknownAndConflictingStacks(string mode)
    {
        var report = NativeAnalysisTests.MakeReport(mode, "B");
        var reader = Read(report, Scans(report));
        reader.Add("idle60", Start + 90, 30, "B");
        reader.Add("idle60", Start + 60, 50, "A");
        reader.Add("idle60", Start - 10, 90, "A");
        reader.Add("idle60", Start - 10, 90, "A");
        reader.Add("idle60", Start + 150, 7, "未知");
        reader.Add("idle60", Start + 200, 6, "0x123456780000");
        // 贯穿 GC 页和非驻留空洞，首尾分别只命中 5、15 字节。
        reader.Add("idle60", Start + Page - 5, 2 * Page + 20, "C.dll+0x4←未知");
        reader.Add("idle60", Start + 3 * Page + 8, 9, "C.dll+0x4←未知");
        reader.Add("afterGc", Start, 4 * Page, "D");
        reader.Add("afterGc", Start + Page, 0, "E");
        var output = new StringWriter();
        reader.Print(output);
        var text = output.ToString();
        Assert.Contains("扫描时差\tidle60\t1\t2\t1", text);
        Assert.Contains($"页归因\tidle60\tReadWrite\t{Page}\t105\t5\t{Page - 138}\t13\t20\t{Page - 105}", text);
        Assert.Contains($"页归因\tidle60\tWriteCombine\t{Page}\t17\t17\t{Page - 17}\t0\t0\t{Page - 17}", text);
        Assert.Contains($"页归因\tafterGc\tReadWrite\t{Page}\t{Page}\t0\t0\t0\t0\t0", text);
        Assert.Contains($"页归因\tafterGc\tWriteCombine\t{Page}\t{Page}\t0\t0\t0\t0\t0", text);
        Assert.Equal(["90\tA", "10\tB", "5\tC.dll+0x4←未知"],
            text.Split(Environment.NewLine).Where(line => line.StartsWith("驻留栈\tidle60\tReadWrite\t"))
                .Select(line => line.Split('\t', 4)[3]));
        Assert.DoesNotContain(Start.ToString(), text);
        Assert.DoesNotContain("12345678", text);
        Assert.Throws<InvalidDataException>(() => reader.Add("idle60", ulong.MaxValue, 1, "A"));
    }

    [Fact]
    public void MissingGcMetadataDoesNotTurnGcPagesIntoOrdinaryReadWriteBytes()
    {
        var report = NativeAnalysisTests.MakeReport("native", "B");
        var scans = Scans(report);
        scans[^2] = scans[^2] with
        {
            GcKnown = false,
            Ranges = [new(Start, Start + 2 * Page, "ReadWriteOrGc", false, true), scans[^2].Ranges[^1]]
        };
        var reader = Read(report, scans);
        reader.Add("idle60", Start, Page * 4, "A");
        var output = new StringWriter();
        reader.Print(output);
        var text = output.ToString();
        Assert.Contains($"驻留页\tidle60\t{3 * Page}\t0\t0\t{Page}\t0\t0\t0\t{2 * Page}", text);
        Assert.DoesNotContain("页归因\tidle60\tReadWrite", text);
        Assert.Contains($"驻留栈\tidle60\tWriteCombine\t{Page}\tA", text);
    }

    [Fact]
    public void RejectsSwappedFilesMissingScansAndOverlappingPages()
    {
        var report = NativeAnalysisTests.MakeReport("native", "B");
        var scans = Scans(report);
        Assert.Throws<InvalidDataException>(() => Read(report, scans[1..]));
        Assert.Throws<InvalidDataException>(() => Read(report, scans[..^1]));
        Assert.Throws<InvalidDataException>(() => Read(report, [.. scans, scans[^1]]));
        var idle = scans[^2];
        foreach (var invalid in new[]
        {
            idle with { Pid = 2 },
            idle with { Name = "tray" },
            idle with { Ranges = [idle.Ranges[0], idle.Ranges[0]] }
        })
            Assert.Throws<InvalidDataException>(() => Read(report, [.. scans[..^2], invalid, scans[^1]]));
    }

    [Fact]
    public void RejectsMismatchedScanTimesAndScansOutsideTheirCheckpointWindow()
    {
        var report = NativeAnalysisTests.MakeReport("va", "B");
        var scans = Scans(report);
        var idle = scans[^2];
        var early = report.Points.Single(p => p.Name == "idle60").Timestamp - 1;
        // secondFrame 不扫页，仍是 idle60 扫描的结束上限。
        var late = report.Points.Single(p => p.Name == "secondFrame").Timestamp + 1;
        foreach (var invalid in new[]
        {
            idle with { Before = idle.Before with { Timestamp = idle.Timestamp + 1 } },
            idle with { After = idle.After with { Timestamp = idle.EndTimestamp + 1 } },
            idle with { Timestamp = early, Before = idle.Before with { Timestamp = early } },
            idle with { EndTimestamp = late, After = idle.After with { Timestamp = late } },
            idle with { Timestamp = idle.EndTimestamp + 1, Before = idle.Before with { Timestamp = idle.EndTimestamp + 1 } }
        })
            Assert.Throws<InvalidDataException>(() => Read(report, [.. scans[..^2], invalid, scans[^1]]));

        var timeout = report.Points[0].Timestamp + (long)ProcessCapture.CaptureTimeout.TotalSeconds * report.ClockFrequency + 1;
        scans[^1] = scans[^1] with { EndTimestamp = timeout, After = scans[^1].After with { Timestamp = timeout } };
        Assert.Throws<InvalidDataException>(() => Read(report, scans));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsInvalidCountersAtEitherEndOfScan(bool before)
    {
        var report = NativeAnalysisTests.MakeReport("native", "B");
        var scans = Scans(report);
        var idle = scans[^2];
        var sample = before ? idle.Before : idle.After;
        foreach (var invalid in new[]
        {
            sample with { PrivateWorkingSet = -1 },
            sample with { PrivateWorkingSet = 0 },
            sample with { PrivateWorkingSet = sample.WorkingSet + 1 },
            sample with { ProcessPeakWorkingSet = sample.WorkingSet - 1 },
            sample with { PrivateBytes = -1 },
            sample with { PrivateBytes = 0 },
            sample with { ProcessPeakCommit = sample.PrivateBytes - 1 },
            sample with { Handles = 0 }
        })
        {
            scans[^2] = before ? idle with { Before = invalid } : idle with { After = invalid };
            Assert.Throws<InvalidDataException>(() => Read(report, scans));
        }
    }

    private static Scan[] Scans(ScenarioReport report) => report.Points
        .Where(p => p.Name is "start" or "resources" or "services" or "mainCreated" or "tray" or
            "firstFrame" or "translated" or "hidden" or "idle60" or "afterGc")
        .Select(p => Make(p.Name, p.Timestamp)).ToArray();

    private static Scan Make(string name, long time)
    {
        var page = (long)Page;
        var before = new MemorySample(time + 1, page * 3, page * 2, page * 4, page * 5, page * 6, 1);
        return new(name, 1, time + 1, time + 2, before, before with { Timestamp = time + 2 },
        [
            new(Start, Start + Page, "ReadWrite", false, true),
            new(Start + Page, Start + 2 * Page, "Gc", false, true),
            new(Start + 3 * Page, Start + 4 * Page, "WriteCombine", true, false)
        ], true);
    }

    private static PageAttribution Read(ScenarioReport report, Scan[] scans)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        var pages = Path.ChangeExtension(path, ".pages.json");
        try
        {
            File.WriteAllText(pages, JsonSerializer.Serialize(scans));
            return new PageAttribution(path, report);
        }
        finally { File.Delete(pages); }
    }
}
