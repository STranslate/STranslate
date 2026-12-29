using MemoryBaseline;
using Microsoft.Data.Sqlite;
using STranslate.Plugin.Translate.OpenAI;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class MemoryBaselineTests
{
    [Fact]
    public void SettingsAcceptanceChecksEveryObjectKindInEveryRun()
    {
        var reports = SettingsReports();
        Assert.True(SettingsLifetime.Verify(reports, TextWriter.Null));
        var points = reports[^1].Points;
        var last = points[^1];
        var counts = last.Settings!;
        // 每次仅让三份报告中的最后一份残留一个对象，中位数仍为零。
        foreach (var retained in new[]
        {
            last with { LiveWindows = 1 },
            last with { Settings = counts with { LivePages = 1 } },
            last with { Settings = counts with { LiveScopes = 1 } },
            last with { Settings = counts with { LiveControls = 1 } }
        })
        {
            points[^1] = retained;
            Assert.False(SettingsLifetime.Verify(reports, TextWriter.Null));
        }
    }

    [Fact]
    public void LegacyReportsAreSeparateFromBuiltInSettingsAcceptance()
    {
        var reports = SettingsReports();
        foreach (var scenario in new[] { "CLegacy", "CLegacyPeers" })
        {
            ScenarioReport.CheckArguments("diagnostic", scenario);
            Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("natural", scenario));
            Assert.Equal(["Translate.GoogleWebsite"], SettingsLifetime.Services(scenario));
            Assert.Equal(scenario == "CLegacyPeers", SettingsLifetime.WalksPeers(scenario));
            var legacy = reports[0] with { Scenario = scenario, Pid = 100 };
            Assert.Throws<InvalidDataException>(() => SettingsLifetime.Verify([.. reports, legacy], TextWriter.Null));
        }
    }

    [Fact]
    public void SettingsAcceptanceRejectsIncompleteOrIncomparableMeasurements()
    {
        var reports = SettingsReports();
        Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("natural", "CPeers"));
        Assert.Throws<InvalidDataException>(() => SettingsLifetime.Verify(reports[..^1], TextWriter.Null));
        Assert.Throws<InvalidDataException>(() => SettingsLifetime.Verify([.. reports, reports[0]], TextWriter.Null));
        var other = reports[^1] with { PackageHash = "other" };
        Assert.Throws<InvalidDataException>(() => SettingsLifetime.Verify([.. reports[..^1], other], TextWriter.Null));
        var points = reports[^1].Points;
        var first = points[2];
        points[2] = first with { Settings = first.Settings! with { Walks = 0, VisitedPeers = 0 } };
        Assert.Throws<InvalidDataException>(() => SettingsLifetime.Verify(reports, TextWriter.Null));
        points[2] = first with { Settings = null };
        Assert.Throws<InvalidDataException>(() => SettingsLifetime.Verify(reports, TextWriter.Null));
    }

    private static ScenarioReport[] SettingsReports()
    {
        var reports = new List<ScenarioReport>();
        foreach (var scenario in new[] { "COcr", "COcrPeers", "C", "CPeers" })
        {
            var single = scenario.StartsWith("COcr", StringComparison.Ordinal);
            for (var run = 0; run < 3; run++)
            {
                var points = new List<Checkpoint>
                {
                    new("start", 1, null, 1, 1, null),
                    new("tray", 2, null, 1, 2, null)
                };
                for (var round = 1; round <= 20; round++)
                {
                    var selections = round * (single ? 1 : 5);
                    var walks = scenario.EndsWith("Peers", StringComparison.Ordinal) ? selections : 0;
                    var counts = new SettingsSnapshot(round, selections, walks, walks * 3,
                        round * (single ? 1 : 2), selections, 1, 1, 1);
                    points.Add(new($"settings{round}", round + 2, null, 1, round + 2, 1, counts));
                }
                points.Add(points[^1] with { Name = "idle60", Timestamp = 82 });
                var collected = points[^1].Settings! with { LivePages = 0, LiveScopes = 0, LiveControls = 0 };
                points.Add(points[^1] with { Name = "afterGc", Timestamp = 83, LiveWindows = 0, Settings = collected });
                var intervals = points.Zip(points.Skip(1), (a, b) => Interval.Between(a, b, [])).ToArray();
                reports.Add(new("diagnostic", scenario, reports.Count + 1, "sample", "package", 1, 0, 1, [.. points], intervals));
            }
        }
        return [.. reports];
    }

    [Fact]
    public void OnlineAndReplayTranslationCannotShareMeasurements()
    {
        const int mib = 1024 * 1024;
        Checkpoint[] points =
        [
            NaturalPoint("start", 1, 5 * mib),
            NaturalPoint("show", 2, mib),
            NaturalPoint("hidden", 3, 2 * mib),
            NaturalPoint("idle60", 63, 3 * mib),
            NaturalPoint("secondFrame", 64, 4 * mib)
        ];
        var intervals = points.Zip(points.Skip(1), (a, b) => Interval.Between(a, b, [])).ToArray();
        var online = new ScenarioReport("natural", "BOnline", 1, "sample", "package", 1, 5, 1, points, intervals);
        var runs = new[] { online, online with { Pid = 2 }, online with { Pid = 3 } };
        Assert.Equal(2, ScenarioReport.Summarize(runs)["操作峰值 PrivateWS MiB"].Median);
        runs[2] = runs[2] with { Scenario = "B" };
        Assert.Throws<InvalidDataException>(() => ScenarioReport.Summarize(runs));
    }

    [Fact]
    public void SummaryRequiresCompleteRunsAndUsesMedianAndRange()
    {
        Assert.Equal(new TimingSummary(2, 3, 97), TimingSummary.From([97, 2, 3]));
        Assert.Equal(new TimingSummary(2, 4, 97), TimingSummary.From([97, 3, 5, 2]));
        Assert.Throws<InvalidDataException>(() => TimingSummary.From([1, 2]));
        Assert.Throws<InvalidDataException>(() => TimingSummary.From([1, 2, double.NaN]));
    }

    [Fact]
    public void OperationPeaksExcludeOtherIntervalsAndLifetimePeaks()
    {
        var start = NaturalPoint("start", 10, 10);
        var end = NaturalPoint("tray", 20, 12);
        var interval = Interval.Between(start, end,
        [
            new(9, 1000, 800, 950, 5000, 6000, 1),
            new(14, 40, 20, 25, 5000, 6000, 1),
            new(18, 35, 30, 50, 5000, 6000, 1),
            new(21, 1500, 900, 1600, 5000, 6000, 1)
        ]);
        Assert.Equal(4, interval.SampleCount);
        Assert.Equal(40, interval.PeakWorkingSet);
        Assert.Equal(30, interval.PeakPrivateWorkingSet);
        Assert.Equal(50, interval.PeakPrivateBytes);
        Assert.Null(interval.AllocatedBytes);
        Assert.Equal(12, Interval.Between(start, end, []).PeakPrivateWorkingSet);
        Assert.Throws<InvalidDataException>(() => Interval.Between(end, start, []));
        Assert.Throws<InvalidDataException>(() => Interval.Between(start, NaturalPoint("tray", 20, 0), []));
    }

    [Fact]
    public void DiagnosticsUseAllocationDeltasAndDoNotPublishWorkingSet()
    {
        var start = new Checkpoint("tray", 10, null, 100, 400, null);
        var end = new Checkpoint("closed", 20, null, 50, 800, 1);
        var interval = Interval.Between(start, end, []);
        Assert.Equal(400, interval.AllocatedBytes);
        Assert.Null(interval.PeakPrivateWorkingSet);
        Assert.Null(interval.PeakWorkingSet);
        Assert.Null(interval.PeakPrivateBytes);
        Assert.Throws<InvalidDataException>(() => Interval.Between(start, end with { Allocated = 300 }, []));
        Assert.Throws<InvalidDataException>(() => Interval.Between(start, NaturalPoint("tray", 20, 10), []));
    }

    [Fact]
    public void ScenarioSummaryRequiresThreeIndependentEquivalentRunsAndSixtySecondsIdle()
    {
        const int mib = 1024 * 1024;
        Checkpoint[] points =
        [
            NaturalPoint("start", 10, mib),
            NaturalPoint("tray", 20, 2 * mib),
            NaturalPoint("idle60", 80, 9 * mib)
        ];
        var intervals = points.Zip(points.Skip(1), (a, b) => Interval.Between(a, b, [])).ToArray();
        var one = new ScenarioReport("natural", "A", 1, "sample", "package", 1, 5, 1, points, intervals);
        var two = one with { Pid = 2 };
        var three = one with { Pid = 3 };
        var summary = ScenarioReport.Summarize([one, two, three]);
        Assert.Equal(2, summary["操作峰值 PrivateWS MiB"].Median);
        Assert.Equal(9, summary["idle60 PrivateWS MiB"].Median);
        Assert.Throws<InvalidDataException>(() => ScenarioReport.Summarize([one, two, one]));
        Assert.Throws<InvalidDataException>(() => ScenarioReport.Summarize([one, two, three with { SampleHash = "changed" }]));
        Assert.Throws<InvalidDataException>(() => ScenarioReport.Summarize([one, two, three with { PackageHash = "other" }]));
        Assert.Throws<InvalidDataException>(() => ScenarioReport.Summarize([one, two, three with { Warmup = "minimal" }]));
        Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("natural", "A", "unknown"));
        Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("natural", "C", "full"));
        Assert.Throws<InvalidDataException>(() => (one with { Mode = "diagnostic" }).Validate());
        Assert.Throws<InvalidDataException>(() => (one with { ClockFrequency = 2 }).Validate());
        Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("natural", "E"));
    }

    [Fact]
    public void IdleMeasurementsRequireFullWaitAndExcludeReopeningFromOperationPeak()
    {
        const int mib = 1024 * 1024;
        foreach (var scenario in new[] { "IdleB", "IdleC", "Idle4K" })
        {
            ScenarioReport.CheckArguments("natural", scenario);
            Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("diagnostic", scenario));
            Assert.Throws<ArgumentException>(() => ScenarioReport.CheckArguments("natural", scenario, "minimal"));
        }

        ScenarioReport Run(int before = 55, int boundary = 60, int after = 70)
        {
            string[] names = ["start", "beforeResources", "resources", "services", "tray", "firstFrame", "closed",
                "idle55", "idle60", "idle70", "secondFrame"];
            int[] seconds = [1, 2, 3, 4, 5, 6, 7, 7 + before, 7 + boundary, 7 + after, 78];
            var points = names.Select((name, i) => NaturalPoint(name, seconds[i] * Stopwatch.Frequency, (i + 1) * mib)).ToArray();
            var intervals = points.Zip(points.Skip(1), (a, b) => Interval.Between(a, b, [])).ToArray();
            return new ScenarioReport("natural", "IdleC", 1, "sample", "package", Stopwatch.Frequency, 5, 1, points, intervals);
        }

        var report = Run();
        var summary = ScenarioReport.Summarize([report, report with { Pid = 2 }, report with { Pid = 3 }]);
        Assert.Equal(7, summary["操作峰值 PrivateWS MiB"].Median);
        Assert.Equal(10, summary["idle70 PrivateWS MiB"].Median);
        Assert.Equal(1000, summary["secondFrame 区间耗时 ms"].Median);
        Assert.Throws<InvalidDataException>(() => Run(before: 54).Validate());
        Assert.Throws<InvalidDataException>(() => Run(boundary: 59).Validate());
        Assert.Throws<InvalidDataException>(() => Run(after: 69).Validate());
        Assert.Throws<InvalidDataException>(() => (report with { Scenario = "IdleB" }).Validate());
        Assert.Throws<InvalidDataException>(() => (report with { Scenario = "Idle4K" }).Validate());
    }

    [Fact]
    public void ProcessCountersReadTheRequestedProcess()
    {
        using var process = Process.GetCurrentProcess();
        var sample = MemorySample.Read(process.SafeHandle);
        Assert.InRange(sample.PrivateWorkingSet, 1, sample.WorkingSet);
        Assert.True(sample.WorkingSet <= sample.ProcessPeakWorkingSet);
        Assert.True(sample.PrivateBytes > 0);
        Assert.True(sample.Handles > 0);
    }

    private static Checkpoint NaturalPoint(string name, long timestamp, long bytes) =>
        new(name, timestamp, new MemorySample(timestamp, bytes * 2, bytes, bytes, bytes * 3, bytes * 3, 1),
            null, null, null);

    [Fact]
    public void SampleSetIsRepeatableAndRejectsChanges()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var first = Path.Combine(root.FullName, "first");
            var second = Path.Combine(root.FullName, "second");
            WpfUiCollection.Run(() =>
            {
                BaselineSamples.Create(first);
                BaselineSamples.Create(second);
                foreach (var (file, width) in new[] { ("ocr-1080p.png", 1920), ("ocr-4k.png", 3840) })
                {
                    using var stream = File.OpenRead(Path.Combine(first, file));
                    var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    Assert.Equal((width, width * 9 / 16, 32), (frame.PixelWidth, frame.PixelHeight, frame.Format.BitsPerPixel));
                }
            });
            Assert.Equal(BaselineSamples.Verify(first), BaselineSamples.Verify(second));
            Assert.Throws<InvalidOperationException>(() => BaselineSamples.Create(first));
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(first, "history.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT COUNT(DISTINCT SourceText), SUM(json_array_length(RawData)),
                    SUM(SourceText LIKE '%river%'), SUM(SourceText = @input),
                    (SELECT COUNT(*) FROM History WHERE Time = (SELECT MAX(Time) FROM History))
                FROM History
                """;
            command.Parameters.AddWithValue("@input", File.ReadAllText(Path.Combine(first, "translation.txt")));
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal([2354, 12396, 235, 0, 32], Enumerable.Range(0, 5).Select(reader.GetInt32).ToArray());
            File.AppendAllText(Path.Combine(second, "translation.txt"), "!");
            Assert.Throws<InvalidDataException>(() => BaselineSamples.Verify(second));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StreamReplaysIdenticallyAndRejectsUnrelatedRequests()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            WpfUiCollection.Run(() => BaselineSamples.Create(directory.FullName));
            using var client = new ReplayClientFactory(directory.FullName).CreateClient("sample");
            for (var i = 0; i < 2; i++)
            {
                using var response = await client.PostAsync("https://replay.invalid/chat", null);
                var lines = (await response.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal("data: [DONE]", lines[^1]);
                Assert.Equal(1025, lines.Length);
                var text = string.Concat(lines[..^1].Select(line =>
                    OpenAIProtocol.ParseStreamLine(OpenAIApiMode.ChatCompletions, line).TextDelta));
                Assert.Equal(4096, text.Length);
                Assert.Equal(BaselineSamples.Reply, text);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsync("https://other.invalid/", null));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
