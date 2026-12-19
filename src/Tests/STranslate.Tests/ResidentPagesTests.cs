using MemoryBaseline;
using PageRange = MemoryBaseline.ResidentPages.Range;

namespace STranslate.Tests;

public class ResidentPagesTests
{
    private static readonly ulong Page = (ulong)Environment.SystemPageSize;

    [Fact]
    public void OnlyConsecutiveResidentPagesWithMatchingSharingFlagsAreMerged()
    {
        List<PageRange> ranges = [];
        // Valid=0 的返回值即使带 Shared 位也不是驻留页。
        uint[] flags = [1, 1, 0x8000, 1, 0x8001, 0x8001];
        for (int i = 0; i < flags.Length; i++)
            ResidentPages.AddPage(ranges, (ulong)i * Page, flags[i], 0x40000, 0x04);

        Assert.Equal(
        [
            new(0, 2 * Page, "Mapped", false, false),
            new(3 * Page, 4 * Page, "Mapped", false, false),
            new(4 * Page, 6 * Page, "Mapped", true, false)
        ], ranges);
    }

    [Fact]
    public void WriteCombineIsAModifierAndPrivateIsIndependentOfTheSharedBit()
    {
        List<PageRange> ranges = [];
        ResidentPages.AddPage(ranges, Page, 1, 0x20000, 0x04);
        ResidentPages.AddPage(ranges, 2 * Page, 1, 0x20000, 0x404);
        ResidentPages.AddPage(ranges, 3 * Page, 1, 0x40000, 0x404);
        ResidentPages.AddPage(ranges, 4 * Page, 1, 0x1000000, 0x04);
        ResidentPages.AddPage(ranges, 5 * Page, 1, 0x20000, 0x40);
        Assert.Equal(
        [
            new(Page, 2 * Page, "ReadWrite", false, true),
            new(2 * Page, 3 * Page, "WriteCombine", false, true),
            new(3 * Page, 4 * Page, "WriteCombine", false, false),
            new(4 * Page, 5 * Page, "Image", false, false),
            new(5 * Page, 6 * Page, "Other", false, true)
        ], ranges);
    }

    [Fact]
    public void CommittedGcSegmentsOnlyCountTheirResidentIntersections()
    {
        PageRange[] ranges =
        [
            new(Page, 5 * Page, "ReadWrite", false, true),
            new(7 * Page, 12 * Page, "ReadWrite", false, true)
        ];
        var split = ResidentPages.SplitGc(ranges,
            [(0, Page), (3 * Page, 8 * Page), (9 * Page, 11 * Page), (12 * Page, 13 * Page)]).ToArray();
        Assert.Equal(
        [
            new(Page, 3 * Page, "ReadWrite", false, true),
            new(3 * Page, 5 * Page, "Gc", false, true),
            new(7 * Page, 8 * Page, "Gc", false, true),
            new(8 * Page, 9 * Page, "ReadWrite", false, true),
            new(9 * Page, 11 * Page, "Gc", false, true),
            new(11 * Page, 12 * Page, "ReadWrite", false, true)
        ], split);
        var snapshot = new ResidentPages.Snapshot("tray", 1, 1, 2, default, default, split, true);
        Assert.Equal((long)Page * 5, snapshot.Totals["Gc"]);
        Assert.Equal((long)Page * 4, snapshot.Totals["ReadWrite"]);
        Assert.Equal((long)Page * 9, snapshot.Totals.Values.Sum());
    }

    [Fact]
    public void UnavailableGcMetadataCannotInflateOrdinaryReadWriteTotals()
    {
        PageRange[] ranges =
        [
            new(Page, 2 * Page, "ReadWrite", false, true),
            new(2 * Page, 4 * Page, "WriteCombine", false, true)
        ];
        var split = ResidentPages.SplitGc(ranges, []).ToArray();
        Assert.Equal([ranges[0] with { Kind = "ReadWriteOrGc" }, ranges[1]], split);
    }
}
