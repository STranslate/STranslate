using MemoryBaseline;
using System.IO;

namespace STranslate.Tests;

public class WprVirtualMemoryTests
{
    private static WprVirtualMemory.Capture Create() =>
        new(42, 10, [("start", 20), ("idle60", 100), ("afterGc", 110)]);

    [Fact]
    public void UsesOriginalEventTimeAndThreadAcrossUnloadAndPartialFree()
    {
        var capture = Create();
        capture.Header(10, 1, 10, TimeSpan.FromSeconds(10), 0, 0);
        capture.Start(15, true);
        capture.Image(16, 0x1000, 0x100, @"C:\private\one.dll");
        capture.Record(17, 42, 1, true, 0x3000, 4096, 8192);
        capture.Record(17, 42, 2, true, 0x3000, 16384, 4096);
        capture.Image(19, 0x1000, 0, "");
        capture.Image(21, 0x1000, 0x100, "two.dll");
        capture.Record(25, 42, 1, true, 0x3000, 32768, 4096);
        capture.Record(101, 42, 2, false, 0x4000, 4096, 4096);
        capture.Record(111, 42, 2, false, 0x8000, 16384, 0);
        capture.Stack(101, 2, [0x1003]);
        capture.Stack(25, 1, [0x1004]);
        capture.Stack(17, 2, [0x1002]);
        capture.Stack(17, 1, [ulong.MaxValue]);
        capture.Stack(17, 1, [0x1001, 0x1002, 0x1100, 0x1003]);

        using var output = new StringWriter();
        var live = new List<(string, ulong, ulong, string)>();
        capture.Write(output, 0, (name, address, size, site) => live.Add((name, address, size, site)));
        Assert.Contains(("idle60", 4096UL, 4096UL, "one.dll+0x1←未知"), live);
        Assert.DoesNotContain(live, x => x.Item1 == "afterGc" && x.Item2 == 4096);
        Assert.Contains(("afterGc", 8192UL, 4096UL, "one.dll+0x1←未知"), live);
        Assert.Contains(("afterGc", 16384UL, 4096UL, "one.dll+0x2"), live);
        Assert.Contains(("afterGc", 32768UL, 4096UL, "two.dll+0x4"), live);
        Assert.DoesNotContain("private", output.ToString());
        Assert.Contains("纯内核栈=1\t跨进程=0\t缺分配栈=0\t缺释放栈=0\t孤栈=0", output.ToString());
    }

    [Fact]
    public void StableOrderingPreservesSameTimeReuseEvenWithoutFreeStacks()
    {
        var capture = Create();
        capture.Header(10, 1, 10, TimeSpan.FromSeconds(10), 0, 0);
        capture.Start(15, true);
        capture.Image(16, 0x1000, 0x100, "one.dll");
        capture.Record(30, 42, 2, false, 0x8000, 4096, 4096);
        capture.Record(30, 42, 1, true, 0x3000, 4096, 4096);
        capture.Record(17, 42, 1, true, 0x3000, 4096, 4096);
        capture.Stack(30, 1, [0x1002]);
        capture.Stack(17, 1, [0x1001]);
        using var output = new StringWriter();
        capture.Write(output, 0);
        Assert.Contains("覆盖=0\t未匹配释放=0", output.ToString());
        Assert.Contains("末端栈\tone.dll+0x2\t0\t4096", output.ToString());
        Assert.Contains("缺分配栈=0\t缺释放栈=1", output.ToString());
    }

    [Fact]
    public void RejectsAmbiguousStacksAndExcludesEarlierPidLifetime()
    {
        var capture = Create();
        capture.Header(10, 1, 10, TimeSpan.FromSeconds(10), 0, 0);
        capture.Start(11, true);
        capture.Record(12, 42, 1, true, 0x3000, 65536, 8192);
        capture.Stop(13);
        capture.Start(15, true);
        capture.Image(16, 0x1000, 0x100, "one.dll");
        capture.Record(20, 42, 1, true, 0x3000, 4096, 4096);
        capture.Record(20, 42, 1, true, 0x3000, 8192, 4096);
        capture.Record(21, 42, 1, true, 0x3000, 16384, 4096);
        capture.Record(22, 99, 2, true, 0x3000, 32768, 4096);
        capture.Stack(20, 1, [0x1001]);
        capture.Stack(21, 1, [0x1001]);
        capture.Stack(21, 1, [0x1002]);
        capture.Stack(22, 2, [0x1003]);
        using var output = new StringWriter();
        capture.Write(output, 0);
        Assert.Contains("未知分配栈=4", output.ToString());
        Assert.Contains("峰值未知字节=16384", output.ToString());
        Assert.Contains("重复栈=1\t重复键=1", output.ToString());
        Assert.Contains("跨进程=1", output.ToString());
        Assert.DoesNotContain("one.dll", output.ToString());
    }

    [Theory]
    [InlineData(21, 10, 0, 0, 0, true)]
    [InlineData(10, 9, 0, 0, 0, true)]
    [InlineData(10, 10, 1, 0, 0, true)]
    [InlineData(10, 10, 0, 1, 0, true)]
    [InlineData(10, 10, 0, 0, 1, true)]
    [InlineData(10, 10, 0, 0, 0, false)]
    public void RequiresMatchingProcessAndCompleteTrace(int start, int duration, int events, int buffers,
        int sourceLost, bool diagnostic)
    {
        var capture = Create();
        capture.Header(start, 1, 10, TimeSpan.FromSeconds(duration), events, buffers);
        capture.Start(15, diagnostic);
        capture.Record(17, 42, 1, true, 0x3000, 4096, 8192);
        Assert.Throws<InvalidDataException>(() => capture.Write(TextWriter.Null, sourceLost));
    }

    [Fact]
    public void RejectsWrongClockAndPidReuseWithinScenario()
    {
        var capture = Create();
        Assert.Throws<InvalidDataException>(() => capture.Header(10, 2, 10, TimeSpan.FromSeconds(10), 0, 0));
        Assert.Throws<InvalidDataException>(() => capture.Header(10, 1, 11, TimeSpan.FromSeconds(10), 0, 0));
        capture.Start(15, true);
        Assert.Throws<InvalidDataException>(() => capture.Stop(109));
        Assert.Throws<InvalidDataException>(() => capture.Start(55, true));
    }
}
