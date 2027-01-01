using STranslate.Services;
using System.Drawing;
using static Windows.Win32.UI.Accessibility.UIA_CONTROLTYPE_ID;

namespace STranslate.Tests;

public class MouseSelectionProbeTests
{
    [Fact]
    public void ResidualTextBesideBlankDragDoesNotBelongToGesture()
    {
        // 原选区高 41 像素，随后在其上方的空白处横向拖动。
        var lines = new[] { new Rectangle(562, 921, 286, 41) };
        Assert.False(MouseSelectionProbe.MatchesGesture(lines, new(1118, 882), new(1234, 880), 12));
        Assert.True(MouseSelectionProbe.MatchesGesture(lines, new(848, 946), new(562, 946), 12));
        Assert.True(MouseSelectionProbe.MatchesGesture(lines, new(650, 932), new(650, 932), 12));
        Assert.False(MouseSelectionProbe.MatchesGesture([], new(650, 932), new(650, 932), 12));
    }

    [Fact]
    public void DragAcrossLinesAllowsReleaseInAdjacentWhitespace()
    {
        Rectangle[] lines = [new(4239, 741, 526, 24), new(4070, 771, 266, 24)];
        Assert.True(MouseSelectionProbe.MatchesGesture(lines, new(4239, 753), new(4709, 788), 8));
        Assert.False(MouseSelectionProbe.MatchesGesture(lines, new(4560, 800), new(4709, 788), 8));
    }

    [Fact]
    public void ControlsWithIndependentInteractionBlockOuterTextEvenWhenTheChildProvidesText()
    {
        foreach (var kind in new[] { UIA_DataGridControlTypeId, UIA_SliderControlTypeId, UIA_ScrollBarControlTypeId,
            UIA_ThumbControlTypeId, UIA_TitleBarControlTypeId, UIA_TreeControlTypeId, UIA_ButtonControlTypeId })
        {
            Assert.True(MouseSelectionProbe.IsBoundary(kind, false));
            var path = Resolve(new(UIA_TextControlTypeId, HasText: true), new(kind), Document);
            Assert.Null(path.Source);
            Assert.False(path.AllowsStartLookup);
        }
        Assert.True(MouseSelectionProbe.IsBoundary(UIA_ListControlTypeId, true));
        Assert.False(MouseSelectionProbe.IsBoundary(UIA_GroupControlTypeId, false));
        Assert.False(MouseSelectionProbe.IsBoundary(UIA_HyperlinkControlTypeId, false));
    }

    [Fact]
    public void EmptyEditDoesNotReadParentEvenInsideTextDocument()
    {
        Assert.Null(Resolve(new(UIA_EditControlTypeId), Document).Source);
        Assert.Equal("0", Resolve(new(UIA_EditControlTypeId, HasText: true), new(UIA_DataGridControlTypeId)).Source);
    }

    private static readonly MouseSelectionProbe.NodeInfo Document = new(UIA_DocumentControlTypeId, HasText: true);

    private static MouseSelectionProbe.SourcePath<string> Resolve(params MouseSelectionProbe.NodeInfo[] nodes) =>
        MouseSelectionProbe.FindOwner("0", n => int.Parse(n) + 1 < nodes.Length ? (int.Parse(n) + 1).ToString() : null,
            n => nodes[int.Parse(n)]);

    [Fact]
    public void OnlyUnownedLayoutCanFallBackToPressLocation()
    {
        var layout = new MouseSelectionProbe.NodeInfo(UIA_PaneControlTypeId);
        Assert.True(Resolve(layout, new(UIA_WindowControlTypeId)).AllowsStartLookup);
        Assert.False(Resolve(layout, new(UIA_EditControlTypeId), Document).AllowsStartLookup);
        Assert.False(Resolve(layout, new(UIA_GroupControlTypeId, Unsafe: true), Document).AllowsStartLookup);
        Assert.False(Resolve(layout, new(UIA_DocumentControlTypeId), Document).AllowsStartLookup);
        Assert.False(Resolve(layout, new(UIA_ButtonControlTypeId), Document).AllowsStartLookup);
        Assert.False(Resolve(layout, new(UIA_ListControlTypeId, OwnsSelection: true), Document).AllowsStartLookup);
    }

    [Fact]
    public void DraggingOutOfAnIndependentControlCannotClaimAnOuterSelection()
    {
        var destination = Resolve(Document);
        foreach (var kind in new[] { UIA_SliderControlTypeId, UIA_ThumbControlTypeId, UIA_ScrollBarControlTypeId,
            UIA_DataGridControlTypeId, UIA_ButtonControlTypeId })
        {
            var origin = Resolve(new(UIA_CustomControlTypeId), new(kind), Document);
            Assert.False(origin.AllowsStartLookup);
            Assert.False(destination.AcceptsOrigin(origin, (_, _) => true));
        }
        Assert.True(destination.AcceptsOrigin(Resolve(Document), string.Equals));
        Assert.False(destination.AcceptsOrigin(Resolve(Document), (_, _) => false));
    }

    [Fact]
    public void ScopedDocumentRequiresSameCellButIndependentTextHasNoParentRestriction()
    {
        var text = new MouseSelectionProbe.NodeInfo(UIA_TextControlTypeId, HasText: true);
        Assert.Equal("1", Resolve(text, Document).Source);
        var tab = new MouseSelectionProbe.NodeInfo(UIA_TabItemControlTypeId, WebRole: "tab");
        var local = Resolve(text, tab, new(UIA_TabControlTypeId), Document);
        Assert.Equal("0", local.Source);
        Assert.Null(local.Restriction);
        var path = Resolve(text, new(UIA_DataItemControlTypeId), new(UIA_DataGridControlTypeId, WebRole: "grid"), Document);
        Assert.Equal("3", path.Source);
        Assert.Equal("1", path.Restriction);
        Assert.True(path.AcceptsOrigin(path, string.Equals));
        Assert.False(path.AcceptsOrigin(path with { Restriction = "other" }, string.Equals));
        Assert.False(path.AcceptsOrigin(path with { Restriction = null }, string.Equals));
    }

    [Fact]
    public void UnownedWhitespaceCannotClaimScopedTextInEitherDirection()
    {
        var layout = new MouseSelectionProbe.NodeInfo(UIA_PaneControlTypeId);
        var cell = new MouseSelectionProbe.NodeInfo(UIA_DataItemControlTypeId);
        var grid = new MouseSelectionProbe.NodeInfo(UIA_DataGridControlTypeId, OwnsSelection: true, WebRole: "grid");
        var text = new MouseSelectionProbe.NodeInfo(UIA_TextControlTypeId);
        var scoped = Resolve(text, cell, grid, Document);
        var gap = Resolve(layout, new(UIA_WindowControlTypeId));
        var inside = Resolve(layout, cell, grid, Document);
        var ordinary = Resolve(text, Document);
        Assert.True(gap.AllowsStartLookup);
        Assert.NotNull(scoped.Restriction);
        foreach (var (a, b, allowed) in new[]
        {
            (scoped, gap, false), (ordinary, gap, true), (gap, gap, false),
            (scoped, inside, true), (scoped, inside with { Restriction = "other" }, false),
            (scoped, Resolve(new(UIA_ButtonControlTypeId), Document), false),
            (scoped, Resolve(new(UIA_EditControlTypeId, Unsafe: true), Document), false)
        })
        {
            Assert.Equal(allowed, a.AcceptsOrigin(b, string.Equals));
            Assert.Equal(allowed, b.AcceptsOrigin(a, string.Equals));
        }
    }

    [Fact]
    public void OrdinaryTableAllowsCrossCellDragsButEachEndpointMustSurviveUntilConfirmation()
    {
        var item = new MouseSelectionProbe.NodeInfo(UIA_DataItemControlTypeId);
        var table = new MouseSelectionProbe.NodeInfo(UIA_TableControlTypeId, WebRole: "table");
        var path = Resolve(new(UIA_TextControlTypeId), item, table, Document);
        Assert.Equal("1", path.DataItem);
        var local = Resolve(new(UIA_TextControlTypeId, HasText: true), item, table, new(UIA_DocumentControlTypeId));
        Assert.Equal("0", local.Source);
        Assert.Equal("1", local.DataItem);
        Assert.Null(path.Restriction);
        Assert.True(path.AcceptsOrigin(path with { DataItem = "other" }, string.Equals));

        var row = new Rectangle(15, 15, 132, 18);
        var preview = new SelectionProof("doc", row, row, 1) { DataItems = ("a", "b") };
        Assert.True(preview.IsSameSelection(new("doc", row, row, 1) { DataItems = ("a", "b") }));
        Assert.False(preview.IsSameSelection(preview with { DataItems = ("c", "b") }));
        Assert.False(preview.IsSameSelection(preview with { DataItems = ("a", "c") }));
        Assert.False(preview.IsSameSelection(preview with { DataItems = ("b", "a") }));
        Assert.False(preview.IsSameSelection(preview with { DataItems = (null, "b") }));
    }

    [Fact]
    public void CellRequiresLogicalAndVisualEvidence()
    {
        var bounds = new Rectangle(10, 10, 100, 30);
        Assert.False(MouseSelectionProbe.WithinScope([new(15, 60, 32, 18)], bounds, 0, 0));
        Assert.False(MouseSelectionProbe.WithinScope([new(15, 15, 32, 18)], bounds, -1, 0));
        Assert.False(MouseSelectionProbe.WithinScope([new(15, 15, 32, 18)], bounds, 1, 1));
        Assert.True(MouseSelectionProbe.WithinScope([new(15, 15, 32, 18)], bounds, 1, -1));
        Assert.True(MouseSelectionProbe.WithinScope([new(15, 15, 32, 18)], bounds, 0, 1));
    }

    [Fact]
    public void SmallReleaseDriftWithMarginStartStillCoversTheSelection()
    {
        Assert.True(MouseSelectionProbe.MatchesGesture([new(100, 200, 300, 20)], new(98, 210), new(402, 221), 6));
        Assert.True(MouseSelectionProbe.MatchesGesture([new(100, 100, 500, 20), new(100, 125, 200, 20)],
            new(95, 110), new(350, 150), 6));
        Assert.False(MouseSelectionProbe.MatchesGesture([new(100, 200, 300, 20)], new(98, 220), new(402, 221), 6));
    }

    [Theory]
    [InlineData(10, 104, 97, 104, false)]
    [InlineData(150, 124, 191, 124, false)]
    [InlineData(100, 126, 215, 126, false)]
    [InlineData(395, 105, 416, 105, false)]
    [InlineData(180, 107, 255, 104, false)]
    [InlineData(80, 110, 371, 110, true)]
    [InlineData(345, 105, 75, 105, true)]
    [InlineData(131, 113, 131, 113, true)]
    [InlineData(174, 124, 174, 124, false)]
    [InlineData(100, 112, 310, 112, true)]
    public void RequireEvidenceBeyondProximity(int x, int y, int u, int v, bool valid)
    {
        Rectangle[] text = [new(100, 100, 200, 20)];
        Assert.Equal(valid, MouseSelectionProbe.MatchesGesture(text, new(x, y), new(u, v), 6));
    }

    [Fact]
    public void SkipEmptyBookendsAndAcceptVisiblePortionOfScrolledSelection()
    {
        Rectangle[] text = [new(80, 90, 0, 20), new(100, 110, 215, 24), new(80, 134, 0, 26)];
        Assert.True(MouseSelectionProbe.MatchesGesture(text, new(101, 124), new(321, 140), 6));
        Rectangle[] scrolled = [new(100, 100, 400, 24), new(100, 300, 400, 24), new(100, 500, 150, 24)];
        Assert.True(MouseSelectionProbe.MatchesGesture(scrolled, new(150, 300), new(420, 512), 6));
    }

    [Fact]
    public void NestedArticleIsReachableButTraversalCannotRunForever()
    {
        var result = MouseSelectionProbe.FindOwner("0", n => (int.Parse(n) + 1).ToString(),
            n => n == "22" ? new(UIA_DocumentControlTypeId, HasText: true) : new(UIA_GroupControlTypeId));
        Assert.Equal("22", result.Source);
        var queries = 0;
        var cycle = MouseSelectionProbe.FindOwner("a", n => { ++queries; return n; }, _ => new(UIA_PaneControlTypeId));
        Assert.Null(cycle.Source);
        Assert.False(cycle.AllowsStartLookup);
        Assert.Equal(1, queries);

        queries = 0;
        var deep = MouseSelectionProbe.FindOwner(new object(), _ => { ++queries; return new object(); },
            _ => new(UIA_CustomControlTypeId));
        Assert.Null(deep.Source);
        Assert.False(deep.AllowsStartLookup);
        Assert.Equal(39, queries);
    }

    [Fact]
    public void WholeWordSnapAllowsTheMiddleThirdOfANarrowWordButNotAnAdjacentDrag()
    {
        Rectangle[] word = [new(100, 100, 30, 20)];
        Assert.True(MouseSelectionProbe.MatchesGesture(word, new(110, 110), new(120, 110), 6));
        Assert.False(MouseSelectionProbe.MatchesGesture(word, new(131, 110), new(141, 110), 6));
    }

    [Fact]
    public void AShortDragCannotClaimAnEntireFragmentedLineOrTwoAdjacentRows()
    {
        Rectangle[] fragments = [new(100, 100, 200, 20), new(300, 100, 200, 20)];
        Rectangle[] rows = [new(100, 100, 400, 20), new(100, 120, 400, 20)];
        Assert.False(MouseSelectionProbe.MatchesGesture(fragments, new(123, 110), new(127, 110), 6));
        Assert.False(MouseSelectionProbe.MatchesGesture(rows, new(123, 118), new(123, 122), 6));
        Assert.True(MouseSelectionProbe.MatchesGesture(fragments, new(498, 110), new(102, 110), 6));
        Assert.True(MouseSelectionProbe.MatchesGesture(rows, new(102, 110), new(498, 130), 6));
    }

    [Fact]
    public void ClickAcceptsOnlyTinyConsistentLayoutShift()
    {
        var first = new Rectangle(45, 61, 100, 24);
        var last = new Rectangle(30, 88, 85, 24);
        var original = new SelectionProof("doc", first, last, 2);
        var shifted = new SelectionProof("doc", first with { X = 46 }, last with { X = 31 }, 2);
        Assert.True(original.IsSameSelection(shifted));
        Assert.False(original.IsSameSelection(shifted with { Source = "another" }));
        var cell = original with { Restriction = "cell-1" };
        Assert.True(cell.IsSameSelection(shifted with { Restriction = "cell-1" }));
        Assert.False(cell.IsSameSelection(shifted with { Restriction = "cell-2" }));
        Assert.False(cell.IsSameSelection(shifted));
        Assert.False(original.IsSameSelection(cell));
        Assert.False(original.IsSameSelection(shifted with { Lines = 1 }));
        Assert.False(original.IsSameSelection(shifted with { Last = last }));
        Assert.False(original.IsSameSelection(shifted with { First = first with { Width = 90 } }));
        Assert.False(original.IsSameSelection(new("doc", first with { X = 60 }, last with { X = 45 }, 2)));
    }

    [Fact]
    public void PartialOldRangeCannotBeReusedByDraggingAShortDistance()
    {
        Rectangle[] rows = [new(100, 10, 80, 18), new(20, 30, 160, 18), new(20, 50, 70, 18)];
        Assert.False(MouseSelectionProbe.MatchesGesture(rows, new(100, 17), new(108, 17), 6));
        Assert.True(MouseSelectionProbe.MatchesGesture(rows, new(82, 36), new(82, 36), 6));
        Assert.False(MouseSelectionProbe.MatchesGesture([rows[0]], new(170, 20), new(179, 20), 6));
        Assert.True(MouseSelectionProbe.MatchesGesture([rows[0]], new(120, 20), new(320, 20), 6));
    }
}
