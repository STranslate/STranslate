using System.IO;
using Block = MemoryBaseline.AllocationTimeline.Block;

namespace MemoryBaseline;

// 按 WPR 记录的地址区间分别重放保留和提交。两种口径有重叠，均不能直接代表驻留量。
internal static class VirtualLifetime
{
    private const uint Commit = 0x1000, Reserve = 0x2000, Decommit = 0x4000, Release = 0x8000;

    internal readonly record struct Operation(long Time, bool Alloc, uint Flags, ulong Address, long Size, string Site);

    // WPR 在解析模块前已按 QPC 稳定排序。两条时间线均拒绝时间倒退。
    internal static void Replay((string Name, long Time)[] points, IEnumerable<Operation> operations, TextWriter output,
        Action<string, ulong, ulong, string>? observeLive = null)
    {
        var reserved = new Regions(points);
        var committed = new Regions(points);
        int count = 0, invalid = 0, unsupported = 0, unknown = 0, unmatched = 0, outside = 0;
        int reserves = 0, commits = 0, decommits = 0, releases = 0, reused = 0;
        long repeated = 0, unobserved = 0;
        foreach (var e in operations)
        {
            if (e.Time < 0 || e.Address == 0 || e.Size < 0 || (ulong)e.Size > ulong.MaxValue - e.Address)
            {
                invalid++;
                continue;
            }
            if (e.Time > points[^1].Time) continue;
            count++;
            committed.Timeline.Advance(e.Time);
            reserved.Timeline.Advance(e.Time);
            var start = e.Address;
            var end = start + (ulong)e.Size;
            if (e.Alloc)
            {
                if ((e.Flags & (Reserve | Commit)) == 0 || (e.Flags & (Decommit | Release)) != 0 || start == end)
                {
                    unsupported++;
                    continue;
                }
                var site = e.Site;
                if (string.IsNullOrWhiteSpace(site) || site.AsSpan().IndexOfAny("\\/:\t\r\n") >= 0 ||
                    site.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || site.Contains("←0x", StringComparison.OrdinalIgnoreCase))
                    site = "未知";
                if (site == "未知") unknown++;
                if ((e.Flags & Reserve) != 0)
                {
                    reserves++;
                    // 新保留意味着旧地址已失效。采集器没见到的释放单列为覆盖。
                    var old = reserved.Remove(start, end, replaced: true);
                    var stale = committed.Remove(start, end, replaced: true);
                    if (old != 0 || stale != 0) reused++;
                    reserved.Add(start, end, site);
                }
                if ((e.Flags & Commit) != 0)
                {
                    commits++;
                    if (!reserved.Covers(start, end)) outside++;
                    repeated += committed.Add(start, end, site);
                }
            }
            else if (e.Flags is Release or Decommit)
            {
                if (e.Flags == Release) releases++;
                else decommits++;
                // 零长度只可从已观测到的保留基址恢复，不能外推到相邻保留区。
                if (start == end && !reserved.TryGetEnd(start, out end))
                {
                    unmatched++;
                    continue;
                }
                var freed = committed.Remove(start, end);
                if (e.Flags == Release)
                {
                    if (reserved.Remove(start, end) == 0 && freed == 0) unmatched++;
                }
                else
                {
                    if (freed == 0) unmatched++;
                    unobserved += (long)(end - start) - freed;
                }
            }
            else unsupported++;
        }

        if (count == 0) throw new InvalidDataException();
        var summary = $"类型=提交\t记录={count}\t保留={reserves}\t提交={commits}\t反提交={decommits}\t释放={releases}" +
            $"\t重复提交字节={repeated}\t未见完整保留的提交={outside}\t覆盖={reused}\t未匹配释放={unmatched}" +
            $"\t未匹配反提交字节={unobserved}\t未知分配栈={unknown}\t无效记录={invalid}\t不支持={unsupported}";
        committed.Timeline.Write(output, summary, committed.Blocks, observeLive);
        reserved.Timeline.Write(output, $"类型=保留\t保留={reserves}\t释放={releases}", reserved.Blocks, prefix: "保留");
    }

    // 存活区间不相交，地址范围为 [start, end)。部分释放仅拆分记录，不重复计入分配。
    private sealed class Regions((string Name, long Time)[] points)
    {
        public readonly AllocationTimeline Timeline = new(points);
        public readonly List<Block> Blocks = [];
        private readonly SortedSet<Block> _live = new(Comparer<Block>.Create((x, y) => x.Address.CompareTo(y.Address)));

        private static ulong Limit(Block block) => block.Address + (ulong)block.Size;

        public bool TryGetEnd(ulong start, out ulong end)
        {
            end = _live.TryGetValue(new() { Address = start }, out var block) ? Limit(block) : 0;
            return end > start;
        }

        private Block? AtOrBefore(ulong start) => _live.GetViewBetween(new(), new() { Address = start }).Max;

        public bool Covers(ulong start, ulong end) => AtOrBefore(start) is { } block && Limit(block) >= end;

        private Block[] Overlaps(ulong start, ulong end)
        {
            if (AtOrBefore(start) is { } previous && Limit(previous) > start) start = previous.Address;
            return [.. _live.GetViewBetween(new() { Address = start }, new() { Address = end - 1 })];
        }

        private void Insert(ulong start, ulong end, string? site, int originalStep = 0)
        {
            var block = new Block { Address = start, Size = (long)(end - start), Site = site, Start = originalStep };
            if (!_live.Add(block)) throw new InvalidDataException();
            Blocks.Add(block);
            if (originalStep == 0) Timeline.Add(block);
        }

        public long Add(ulong start, ulong end, string site)
        {
            long repeated = 0;
            foreach (var existing in Overlaps(start, end))
            {
                if (existing.Address > start) Insert(start, existing.Address, site);
                repeated += (long)(Math.Min(end, Limit(existing)) - Math.Max(start, existing.Address));
                start = Limit(existing);
            }
            if (start < end) Insert(start, end, site);
            return repeated;
        }

        public long Remove(ulong start, ulong end, bool replaced = false)
        {
            long removed = 0;
            foreach (var block in Overlaps(start, end))
            {
                _live.Remove(block);
                var left = Math.Max(start, block.Address);
                var right = Math.Min(end, Limit(block));
                if (block.Address < left) Insert(block.Address, left, block.Site, block.Start);
                if (right < Limit(block)) Insert(right, Limit(block), block.Site, block.Start);
                block.Address = left;
                block.Size = (long)(right - left);
                Timeline.Release(block, replaced);
                removed += block.Size;
            }
            return removed;
        }
    }
}
