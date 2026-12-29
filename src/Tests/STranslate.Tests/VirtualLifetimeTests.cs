using MemoryBaseline;
using System.IO;
using Operation = MemoryBaseline.VirtualLifetime.Operation;

namespace STranslate.Tests;

public class VirtualLifetimeTests
{
    private const int Commit = 0x1000, Reserve = 0x2000, Decommit = 0x4000, Release = 0x8000;
    private const int Page = 4096;

    private static Operation Event(int time, int flags, int first, int pages, string site = "module") =>
        new(time, flags is not (Decommit or Release), (uint)flags, (ulong)first * Page, (long)pages * Page, site);

    private static string Replay(Operation[] events, Action<string, ulong, ulong, string>? observe = null)
    {
        using var output = new StringWriter();
        VirtualLifetime.Replay([("start", 1), ("idle60", 10), ("afterGc", 20)], events, output, observe);
        return output.ToString();
    }

    [Fact]
    public void RecommitCountsOnlyNewPagesAndDecommitPreservesReservation()
    {
        var text = Replay([
            Event(1, Reserve, 1, 5, "reserved"),
            Event(2, Commit, 2, 2, "first"),
            Event(3, Commit, 3, 3, "second"),
            Event(10, Decommit, 3, 2),
            Event(11, Commit, 3, 2, "third"),
            Event(20, Release, 1, 0),
            Event(21, Commit, 5, 1)
        ]);
        Assert.Contains("保留=1\t提交=3\t反提交=1\t释放=1\t重复提交字节=4096", text);
        Assert.Contains("保留检查点\tidle60\t20480\t0\t0", text);
        Assert.Contains("检查点\tidle60\t8192\t16384\t8192\t0\t16384", text);
        Assert.Contains("检查点\tafterGc\t0\t8192\t16384\t0\t16384", text);
        Assert.Contains("峰值栈\tfirst\t8192\t0\t8192\t0,4096,4096\t4096", text);
        Assert.Contains("峰值栈\tsecond\t8192\t0\t8192\t0,4096,4096\t4096", text);
        Assert.DoesNotContain("空闲栈\tthird", text);
    }

    [Fact]
    public void PartialReleaseAndReusedAddressesPreserveOnlyUnaffectedFragments()
    {
        var live = new List<(string, ulong, ulong, string)>();
        var text = Replay([
            Event(1, Reserve | Commit, 1, 4, "original"),
            Event(2, Release, 2, 2),
            Event(2, Reserve | Commit, 2, 1, "middle"),
            Event(11, Reserve, 1, 1, "new"),
            Event(12, Release, 2, 0)
        ], (name, start, size, site) => live.Add((name, start, size, site)));
        Assert.Contains("覆盖=1\t未匹配释放=0", text);
        Assert.Contains("检查点\tafterGc\t4096\t0\t4096\t0\t12288\t4096", text);
        Assert.Contains("末端栈\toriginal\t16384\t4096\t16384\t0,8192,0\t8192", text);
        Assert.Equal(4, live.Count);
        Assert.Contains(("idle60", 4096UL, 4096UL, "original"), live);
        Assert.Contains(("idle60", 8192UL, 4096UL, "middle"), live);
        Assert.Contains(("idle60", 16384UL, 4096UL, "original"), live);
        Assert.Contains(("afterGc", 16384UL, 4096UL, "original"), live);
    }

    [Fact]
    public void UnknownReservationsAndInvalidRecordsAreCountedWithoutInventingFreedBytes()
    {
        var text = Replay([
            Event(1, Commit, 2, 2, @"C:\private\file.dll"),
            Event(2, Decommit, 1, 2),
            Event(3, Release, 3, 0),
            Event(4, Release, 8, 1),
            Event(5, 0x80000, 3, 1),
            Event(6, Commit, 0, 1),
            new(6, true, Commit, ulong.MaxValue, 4096, "bad"),
            Event(7, Commit, 1, -1),
            Event(-1, Commit, 1, 1)
        ]);
        Assert.Contains("未见完整保留的提交=1", text);
        Assert.Contains("未匹配释放=2\t未匹配反提交字节=4096\t未知分配栈=1\t无效记录=4\t不支持=1", text);
        Assert.Contains("检查点\tidle60\t4096\t0\t4096\t4096\t8192", text);
        Assert.DoesNotContain("private", text);
        Assert.Throws<InvalidDataException>(() => Replay([]));
        Assert.Throws<InvalidDataException>(() => Replay([Event(2, Commit, 1, 1), Event(1, Release, 1, 1)]));
    }

    [Theory]
    [InlineData("module\tcolumn")]
    [InlineData("module\r\nrow")]
    [InlineData("module←0x123456")]
    [InlineData("0x123456")]
    public void InvalidStackTextDoesNotEnterOutput(string site)
    {
        var text = Replay([Event(1, Commit, 1, 1, site)]);
        Assert.Contains("未知分配栈=1", text);
        Assert.DoesNotContain(site, text);
    }

    [Fact]
    public void FragmentedIntervalsAgreeWithAPageByPageReplay()
    {
        const int count = 48;
        var random = new Random(41);
        var operations = new List<Operation> { Event(1, Reserve, 1, count) };
        var expected = new Dictionary<(string, int), string>();
        var pages = new string?[count + 1];
        foreach (var (name, time) in new[] { ("idle60", 10), ("afterGc", 20) })
        {
            for (var i = 0; i < 200; i++)
            {
                int first = random.Next(1, count + 1);
                int end = random.Next(first + 1, count + 2);
                bool commit = random.Next(2) == 1;
                var site = $"module+0x{operations.Count:X}";
                operations.Add(Event(time, commit ? Commit : Decommit, first, end - first, site));
                for (int p = first; p < end; p++) pages[p] = commit ? pages[p] ?? site : null;
            }
            for (int p = 1; p <= count; p++)
                if (pages[p] is { } site) expected.Add((name, p), site);
        }
        var actual = new Dictionary<(string, int), string>();
        Replay([.. operations], (name, start, size, site) =>
        {
            for (ulong address = start; address < start + size; address += Page)
                actual.Add((name, (int)(address / Page)), site);
        });
        Assert.Equal(expected.OrderBy(p => p.Key), actual.OrderBy(p => p.Key));
    }
}
