using MemoryBaseline;
using System.IO;

namespace STranslate.Tests;

public class HeapLifetimeTests
{
    private static HeapLifetime.Ledger Create() => new([("start", 1), ("idle60", 10), ("afterGc", 20)]);

    [Fact]
    public void DelayedStacksFollowTheOriginalAllocationAcrossFreeAndReuse()
    {
        var ledger = Create();
        ledger.Allocate(1, 7, 1, 100, 90);
        ledger.Allocate(1, 8, 2, 100, 20);
        ledger.Free(2, 8, 1, 100);
        ledger.Allocate(10, 7, 1, 100, 40);
        ledger.Destroy(11, 2);
        ledger.Stack(1, 7, "first");
        ledger.Stack(1, 8, "second");
        ledger.Stack(10, 7, "reused");
        ledger.Free(21, 7, 1, 100);

        using var output = new StringWriter();
        var live = new List<(string, ulong, ulong, string)>();
        ledger.Write(output, 0, (name, address, bytes, site) => live.Add((name, address, bytes, site)));
        Assert.Equal([("idle60", 100UL, 20UL, "second"), ("idle60", 100UL, 40UL, "reused"),
            ("afterGc", 100UL, 40UL, "reused")], live);
        var text = output.ToString();
        Assert.Contains("检查点\tstart\t110\t110\t0\t0\t110", text);
        Assert.Contains("检查点\tidle60\t60\t40\t90\t0\t110", text);
        Assert.Contains("检查点\tafterGc\t40\t0\t20\t0\t60", text);
        Assert.Contains("峰值栈\tfirst\t90\t0\t90\t0,90,0\t0", text);
        Assert.Contains("空闲栈\tsecond\t20\t0\t20\t0,0,20\t20", text);
        Assert.Contains("分配=3\t重分配=0\t释放=1\t销毁=1", text);
    }

    [Fact]
    public void InPlaceAndMovedReallocationsReplaceOnlyMatchingBlocksAndFailureKeepsOldAddress()
    {
        var ledger = Create();
        ledger.Allocate(1, 1, 1, 100, 10);
        ledger.Allocate(2, 1, 1, 100, 30, old: 100);
        ledger.Allocate(3, 1, 1, 0, 90, old: 100);
        ledger.Allocate(11, 1, 1, 200, 5, old: 100);
        ledger.Allocate(12, 1, 1, 300, 4, old: 400);
        ledger.Free(13, 1, 1, 100);
        using var output = new StringWriter();
        ledger.Write(output, 0);
        var text = output.ToString();
        Assert.Contains("重分配=4", text);
        Assert.Contains("空地址=1\t未知释放=1\t未知旧址=1\t同址覆盖=0", text);
        Assert.Contains("检查点\tidle60\t30\t30\t10\t30\t30", text);
        Assert.Contains("检查点\tafterGc\t9\t9\t30\t9\t30", text);
    }

    [Fact]
    public void CompoundReallocationDoesNotCountTheNewBlockTwiceOrFreeAReusedAddress()
    {
        var ledger = Create();
        ledger.Allocate(1, 1, 1, 100, 10);
        ledger.Allocate(2, 1, 1, 200, 30);
        ledger.Free(3, 1, 1, 100);
        ledger.Allocate(4, 2, 1, 100, 5);
        ledger.Allocate(5, 1, 1, 200, 30, old: 100);
        ledger.Stack(2, 1, "new");
        ledger.Stack(5, 1, "wrapper");
        using var output = new StringWriter();
        ledger.Write(output, 0);
        var text = output.ToString();
        Assert.Contains("复合重分配=1", text);
        Assert.Contains("未知旧址=0\t同址覆盖=0", text);
        Assert.Contains("检查点\tidle60\t35\t35\t10\t5\t40", text);
        Assert.Contains("末端栈\tnew\t30\t30\t30", text);
        Assert.DoesNotContain("wrapper", text);
    }

    [Fact]
    public void MissingAmbiguousAndPartialStacksRemainVisibleAlongsideUnmatchedEvents()
    {
        var ledger = Create();
        ledger.Stack(2, 2, "orphan");
        ledger.Allocate(1, 1, 1, 100, 50);
        ledger.Allocate(2, 1, 1, 100, 10);
        ledger.Stack(2, 1, "a");
        ledger.Stack(2, 1, "b");
        ledger.Allocate(3, 1, 1, 200, 20);
        ledger.Allocate(3, 1, 1, 300, 30);
        ledger.Stack(3, 1, "collision");
        ledger.Allocate(4, 1, 1, 400, 40);
        ledger.Stack(4, 1, "module←未知");
        using var output = new StringWriter();
        ledger.Write(output, 0);
        var text = output.ToString();
        Assert.Contains("同址覆盖=1\t覆盖字节=50", text);
        Assert.Contains("缺栈=2\t孤栈=1\t重复栈=1\t重复键=1", text);
        Assert.Contains("丢失事件=0\t丢失缓冲区=0", text);
        Assert.Contains("检查点\tidle60\t100\t100\t0\t60\t100\t50\t40", text);
        Assert.Contains("峰值未知字节=60\t峰值部分解析字节=40", text);
        Assert.DoesNotContain("collision", text);
    }

    [Fact]
    public void RejectsLossBeforeEmittingAllocationRanksOrResidentBytes()
    {
        var ledger = Create();
        ledger.Allocate(1, 1, 1, 100, 90);
        using var output = new StringWriter();
        Assert.Throws<InvalidDataException>(() => ledger.Write(output, 1));
        Assert.Throws<InvalidDataException>(() => ledger.Write(output, 0, buffersLost: 1));
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void RankingUsesTheGlobalPeakAndEachSnapshotIndependently()
    {
        var ledger = Create();
        ledger.Allocate(1, 1, 1, 100, 80);
        ledger.Stack(1, 1, "peak");
        ledger.Allocate(2, 1, 1, 200, 50);
        ledger.Stack(2, 1, "idle");
        ledger.Free(3, 1, 1, 100);
        ledger.Allocate(11, 1, 1, 300, 60);
        ledger.Stack(11, 1, "end");
        using var output = new StringWriter();
        ledger.Write(output, 0);
        var rows = output.ToString().Split(Environment.NewLine);
        Assert.StartsWith("峰值栈\tpeak\t", rows.First(r => r.StartsWith("峰值栈")));
        Assert.StartsWith("空闲栈\tidle\t", rows.First(r => r.StartsWith("空闲栈")));
        Assert.StartsWith("末端栈\tend\t", rows.First(r => r.StartsWith("末端栈")));
    }

    [Fact]
    public void ZeroLengthRequestsHaveAnAddressButFailedAllocationsDoNot()
    {
        var ledger = Create();
        ledger.Allocate(1, 1, 1, 100, 0);
        ledger.Allocate(2, 1, 1, 0, 30);
        ledger.Free(20, 1, 1, 100);
        var live = new List<(string, ulong, ulong)>();
        ledger.Write(TextWriter.Null, 0, (name, address, bytes, _) => live.Add((name, address, bytes)));
        Assert.Equal([("idle60", 100UL, 0UL)], live);
    }

    [Fact]
    public void RejectsIncompleteTimelinesAndOutOfOrderHeapEvents()
    {
        var ledger = Create();
        Assert.Throws<InvalidDataException>(() => ledger.Write(TextWriter.Null, 0));
        Assert.Throws<InvalidDataException>(() => new HeapLifetime.Ledger([("idle60", 5), ("afterGc", 4)]));
        Assert.Throws<InvalidDataException>(() => new HeapLifetime.Ledger([("start", 1), ("idle60", 2)]));
        ledger.Allocate(4, 1, 1, 100, 90);
        Assert.Throws<InvalidDataException>(() => ledger.Free(3, 1, 1, 100));
    }
}
