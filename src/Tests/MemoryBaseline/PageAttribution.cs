using System.IO;
using System.Text.Json;

namespace MemoryBaseline;

// 堆请求和 VA 提交分别与各自进程的驻留页求交。两种口径可能覆盖同一批页，不能相加。
internal sealed class PageAttribution
{
    private readonly record struct Edge(ulong Address, string Stack, int Delta);

    private readonly ResidentPages.Snapshot[] _scans;
    private readonly Dictionary<string, long> _pointTimes = [];
    private readonly Dictionary<string, List<Edge>> _edges = new() { ["idle60"] = [], ["afterGc"] = [] };

    internal PageAttribution(string reportPath, ScenarioReport report)
    {
        report.Validate();
        if (report.Mode is not ("native" or "va") || report.Pid <= 0 || report.Points[^1].Name != "afterGc")
            throw new InvalidDataException();
        using var file = File.OpenRead(Path.ChangeExtension(reportPath, ".pages.json"));
        _scans = JsonSerializer.Deserialize<ResidentPages.Snapshot[]>(file) ?? throw new InvalidDataException();

        // 子进程先记 QPC，再等父进程完成页扫描，随后才能进入下一个检查点。
        var next = 0;
        for (int i = 0; i < report.Points.Length; i++)
        {
            var point = report.Points[i];
            if (!ScenarioRun.NeedsPageScan(point.Name)) continue;
            if (!_pointTimes.TryAdd(point.Name, point.Timestamp) || next >= _scans.Length) throw new InvalidDataException();
            var scan = _scans[next++];
            if (scan is null || scan.Pid != report.Pid || scan.Name != point.Name ||
                scan.Timestamp != scan.Before.Timestamp || scan.EndTimestamp != scan.After.Timestamp ||
                !ValidCounters(scan.Before) || !ValidCounters(scan.After) ||
                point.Timestamp < 0 || point.Timestamp > scan.Timestamp || scan.Timestamp > scan.EndTimestamp ||
                (i + 1 < report.Points.Length && scan.EndTimestamp > report.Points[i + 1].Timestamp) ||
                // 末点没有后继检查点，沿用 ProcessCapture 的整轮超时上限。
                (scan.EndTimestamp - report.Points[0].Timestamp) / (double)report.ClockFrequency > ProcessCapture.CaptureTimeout.TotalSeconds ||
                scan.Ranges is not { Length: > 0 })
                throw new InvalidDataException();

            ulong end = 0;
            var pageSize = (ulong)Environment.SystemPageSize;
            foreach (var range in scan.Ranges)
            {
                if (range.Start < end || range.Start >= range.End || range.Start % pageSize != 0 || range.End % pageSize != 0 ||
                    range.Kind is not ("Gc" or "ReadWrite" or "ReadWriteOrGc" or "WriteCombine" or "Mapped" or "Image" or "Other") ||
                    (range.Kind is "ReadWrite" or "ReadWriteOrGc" && !range.Private) ||
                    (range.Kind is "Gc" or "ReadWrite" && !scan.GcKnown) || (range.Kind == "ReadWriteOrGc" && scan.GcKnown))
                    throw new InvalidDataException();
                end = range.End;
            }
        }
        if (next != _scans.Length) throw new InvalidDataException();
    }

    // 扫描期间工作集可变，不要求逐页合计与任一端点完全相同。
    private static bool ValidCounters(MemorySample sample) =>
        sample.PrivateWorkingSet > 0 && sample.PrivateWorkingSet <= sample.WorkingSet &&
        sample.WorkingSet <= sample.ProcessPeakWorkingSet && sample.PrivateBytes > 0 &&
        sample.PrivateBytes <= sample.ProcessPeakCommit && sample.Handles > 0;

    internal void Add(string checkpoint, ulong start, ulong size, string stack)
    {
        if (!_edges.TryGetValue(checkpoint, out var edges) || size > ulong.MaxValue - start)
            throw new InvalidDataException();
        if (size == 0) return;
        // 仅保留已解析的模块相对偏移，未解析的原始指针和破坏 TSV 的输入归入未知栈。
        if (string.IsNullOrWhiteSpace(stack) || stack.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            stack.Contains("←0x", StringComparison.OrdinalIgnoreCase) || stack.AsSpan().IndexOfAny('\t', '\r', '\n') >= 0)
            stack = "未知";
        edges.Add(new(start, stack, 1));
        edges.Add(new(start + size, stack, -1));
    }

    internal void Print(TextWriter output)
    {
        output.WriteLine("驻留页列\t名称\t总驻留B\tGCB\t普通读写B\t写合并B\t映射B\t映像B\t其他B\t普通读写或GCB" +
            "\tMEM_PRIVATE驻留B\t不可共享B\t扫描前工作集B\t扫描后工作集B\t扫描前专用工作集B\t扫描后专用工作集B\tGC段已识别");
        output.WriteLine("页归因列\t名称\t类别\t驻留B\t有栈B\t其中部分解析B\t无记录B\t未知栈B\t冲突B\t未归因B");
        output.WriteLine("驻留栈列\t名称\t类别\t交集B\t模块与偏移");
        output.WriteLine("扫描时差列\t名称\t检查点至开始QPC\t检查点至结束QPC\t扫描耗时QPC");
        foreach (var scan in _scans)
        {
            var point = _pointTimes[scan.Name];
            output.WriteLine($"扫描时差\t{scan.Name}\t{scan.Timestamp - point}\t{scan.EndTimestamp - point}\t{scan.EndTimestamp - scan.Timestamp}");
            var totals = scan.Totals;
            long Bytes(string kind) => totals.GetValueOrDefault(kind);
            var privateBytes = scan.Ranges.Where(r => r.Private).Sum(r => (long)(r.End - r.Start));
            var unshared = scan.Ranges.Where(r => !r.Shared).Sum(r => (long)(r.End - r.Start));
            output.WriteLine($"驻留页\t{scan.Name}\t{totals.Values.Sum()}\t{Bytes("Gc")}\t{Bytes("ReadWrite")}\t{Bytes("WriteCombine")}" +
                $"\t{Bytes("Mapped")}\t{Bytes("Image")}\t{Bytes("Other")}\t{Bytes("ReadWriteOrGc")}\t{privateBytes}\t{unshared}" +
                $"\t{scan.Before.WorkingSet}\t{scan.After.WorkingSet}\t{scan.Before.PrivateWorkingSet}\t{scan.After.PrivateWorkingSet}\t{scan.GcKnown}");
            if (!_edges.TryGetValue(scan.Name, out var edges)) continue;

            var readWrite = new Coverage();
            var writeCombine = new Coverage();
            Intersect(scan.Ranges, edges, readWrite, writeCombine);
            if (scan.GcKnown) readWrite.Print(output, scan.Name, "ReadWrite", Bytes("ReadWrite"));
            writeCombine.Print(output, scan.Name, "WriteCombine", Bytes("WriteCombine"));
        }
    }

    // 两组区间均按地址递增扫描。按栈维护活动区间数，同栈重叠取并集，异栈重叠单列冲突。
    private static void Intersect(ResidentPages.Range[] ranges, List<Edge> edges, Coverage readWrite, Coverage writeCombine)
    {
        edges.Sort((a, b) => a.Address.CompareTo(b.Address));
        var active = new Dictionary<string, int>();
        var index = 0;
        foreach (var range in ranges)
        {
            if (range.Kind is not ("ReadWrite" or "WriteCombine")) continue;
            var coverage = range.Kind == "ReadWrite" ? readWrite : writeCombine;
            var cursor = range.Start;
            while (index < edges.Count && edges[index].Address < range.End)
            {
                var edge = edges[index++];
                if (edge.Address > cursor)
                {
                    coverage.Count(active, (long)(edge.Address - cursor));
                    cursor = edge.Address;
                }
                var count = active.GetValueOrDefault(edge.Stack) + edge.Delta;
                if (count == 0) active.Remove(edge.Stack);
                else active[edge.Stack] = count;
            }
            coverage.Count(active, (long)(range.End - cursor));
        }
    }

    private sealed class Coverage
    {
        private readonly Dictionary<string, long> _stacks = [];
        private long _conflict;

        public void Count(Dictionary<string, int> active, long bytes)
        {
            if (active.Count == 0) return;
            if (active.Count > 1)
            {
                _conflict += bytes;
                return;
            }
            var stack = active.Keys.First();
            _stacks[stack] = _stacks.GetValueOrDefault(stack) + bytes;
        }

        public void Print(TextWriter output, string name, string kind, long total)
        {
            _stacks.Remove("未知", out var unknown);
            var known = _stacks.Values.Sum();
            var partial = _stacks.Where(s => s.Key.EndsWith("←未知", StringComparison.Ordinal)).Sum(s => s.Value);
            var unmatched = total - known - unknown - _conflict;
            output.WriteLine($"页归因\t{name}\t{kind}\t{total}\t{known}\t{partial}\t{unmatched}\t{unknown}\t{_conflict}\t{total - known}");
            foreach (var (stack, bytes) in _stacks.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).Take(12))
                output.WriteLine($"驻留栈\t{name}\t{kind}\t{bytes}\t{stack}");
        }
    }
}
