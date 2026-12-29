using Microsoft.Diagnostics.Runtime;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace MemoryBaseline;

// 原生跟踪由父进程扫描子进程，渲染对照只扫描自身的写合并区。地址区间仅供本机与分配栈求交。
internal static class ResidentPages
{
    private const uint MemCommit = 0x1000, MemPrivate = 0x20000, MemMapped = 0x40000, MemImage = 0x1000000;
    private const uint PageReadWrite = 0x04, PageWriteCombine = 0x400;
    private const uint Valid = 1, Shared = 1 << 15;
    private static readonly ulong PageSize = (ulong)Environment.SystemPageSize;

    // [Start, End) 全部驻留。Private 是 VirtualQueryEx 的 MEM_PRIVATE。
    // Shared 是 QueryWorkingSetEx 的可共享位，与区域类型独立，例如写时复制后的映像页。
    internal readonly record struct Range(ulong Start, ulong End, string Kind, bool Shared, bool Private);

    internal sealed record Snapshot(string Name, int Pid, long Timestamp, long EndTimestamp,
        MemorySample Before, MemorySample After, Range[] Ranges, bool GcKnown)
    {
        public Dictionary<string, long> Totals => Ranges.GroupBy(r => r.Kind)
            .ToDictionary(g => g.Key, g => g.Sum(r => checked((long)(r.End - r.Start))));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Region
    {
        public nuint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Page
    {
        public nuint Address, Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(SafeProcessHandle process, nuint address, out Region region, nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32QueryWorkingSetEx(SafeProcessHandle process, [In, Out] Page[] pages, uint bytes);

    public static Snapshot Capture(Process child, string name)
    {
        if (!Environment.Is64BitProcess || child.Id == Environment.ProcessId || child.HasExited)
            throw new InvalidOperationException();
        var before = MemorySample.Read(child.SafeHandle);
        var ranges = Scan(child);
        var after = MemorySample.Read(child.SafeHandle);
        // 先固定本次驻留结果，再读取 GC 段，避免把诊断读取引入的缺页计入本次结果。
        var segments = GcSegments(child);
        return new(name, child.Id, before.Timestamp, after.Timestamp, before, after,
            [.. SplitGc(ranges, segments)], segments.Length != 0);
    }

    // 渲染对照只查询写合并区。软件渲染可能完全没有这类页，不附加 CLR 或读取 GC 段。
    internal static long WriteCombineBytes(Process process) =>
        Scan(process, writeCombineOnly: true).Sum(r => checked((long)(r.End - r.Start)));

    private static List<Range> Scan(Process child, bool writeCombineOnly = false)
    {
        var handle = child.SafeHandle;
        var ranges = new List<Range>();
        var pages = new Page[4096];
        var regionSize = (nuint)Marshal.SizeOf<Region>();
        var pageBytes = (uint)Marshal.SizeOf<Page>();
        ulong cursor = 0;
        while (true)
        {
            var size = VirtualQueryEx(handle, (nuint)cursor, out var region, regionSize);
            if (size == 0)
            {
                var error = Marshal.GetLastWin32Error();
                // 到达可访问地址上界后 VirtualQueryEx 返回 ERROR_INVALID_PARAMETER。
                if (error == 87 && cursor > 0 && (writeCombineOnly || ranges.Count > 0) && !child.HasExited) return ranges;
                throw new Win32Exception(error);
            }
            var end = checked((ulong)region.BaseAddress + region.RegionSize);
            if (size != regionSize || end <= cursor || end % PageSize != 0)
                throw new InvalidDataException();
            if (region.State == MemCommit && (!writeCombineOnly || (region.Protect & PageWriteCombine) != 0))
            {
                while (cursor < end)
                {
                    var count = (int)Math.Min((ulong)pages.Length, (end - cursor) / PageSize);
                    for (int i = 0; i < count; i++, cursor += PageSize)
                        pages[i] = new Page { Address = (nuint)cursor };
                    if (!K32QueryWorkingSetEx(handle, pages, pageBytes * (uint)count))
                        throw new Win32Exception();
                    for (int i = 0; i < count; i++)
                        AddPage(ranges, pages[i].Address, pages[i].Attributes, region.Type, region.Protect);
                }
            }
            cursor = end;
        }
    }

    internal static void AddPage(List<Range> ranges, ulong address, ulong attributes, uint type, uint protect)
    {
        if ((attributes & Valid) == 0) return;
        var kind = type switch
        {
            _ when (protect & PageWriteCombine) != 0 => "WriteCombine",
            MemPrivate when protect == PageReadWrite => "ReadWrite",
            MemMapped => "Mapped",
            MemImage => "Image",
            _ => "Other"
        };
        var page = new Range(address, address + PageSize, kind, (attributes & Shared) != 0, type == MemPrivate);
        if (ranges.Count > 0 && ranges[^1] is var last && last.End == address &&
            last.Kind == kind && last.Shared == page.Shared && last.Private == page.Private)
            ranges[^1] = last with { End = page.End };
        else
            ranges.Add(page);
    }

    // 无挂起读取段边界，不遍历对象。扫描与 GC 元数据不是原子快照，后台 GC 仍可能令估算产生偏差。
    private static (ulong Start, ulong End)[] GcSegments(Process child)
    {
        try
        {
            using var target = DataTarget.AttachToProcess(child.Id, suspend: false);
            using var runtime = target.ClrVersions.Single().CreateRuntime();
            if (!runtime.Heap.CanWalkHeap) return [];
            // 从首对象所在页起算，避免段头偏移使冻结段多算前一页。
            var segments = runtime.Heap.Segments
                .Select(s => (Start: s.Start / PageSize * PageSize, s.CommittedMemory.End))
                .OrderBy(s => s.Start).ToArray();
            ulong end = 0;
            foreach (var segment in segments)
            {
                if (segment.Start < end || segment.Start >= segment.End || segment.End % PageSize != 0)
                    return [];
                end = segment.End;
            }
            return segments;
        }
        catch (Exception) when (!child.HasExited)
        {
            return [];
        }
    }

    internal static IEnumerable<Range> SplitGc(IEnumerable<Range> ranges, (ulong Start, ulong End)[] segments)
    {
        int index = 0;
        foreach (var range in ranges)
        {
            if (segments.Length == 0)
            {
                yield return range.Kind == "ReadWrite" ? range with { Kind = "ReadWriteOrGc" } : range;
                continue;
            }

            var start = range.Start;
            while (index < segments.Length && segments[index].Start < range.End)
            {
                var segment = segments[index];
                if (segment.Start > start)
                    yield return range with { Start = start, End = segment.Start };
                if (segment.End > start)
                {
                    var limit = Math.Min(range.End, segment.End);
                    yield return range with { Start = Math.Max(start, segment.Start), End = limit, Kind = "Gc" };
                    start = limit;
                }
                if (segment.End > range.End) break;
                index++;
            }
            if (start < range.End)
                yield return range with { Start = start };
        }
    }
}
