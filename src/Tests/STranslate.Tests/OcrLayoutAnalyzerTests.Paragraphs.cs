using STranslate.Core;
using STranslate.Plugin;

namespace STranslate.Tests;

public partial class OcrLayoutAnalyzerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HardBreakInsideTextParagraphSurvivesFlatClonesAndRowJoining(bool sameRow)
    {
        var first = Box("Open this file", 0, 0, 130, 20);
        first.BreakAfter = OcrBreakType.LineBreak;
        var second = Box("Always show this panel", sameRow ? 138 : 0, sameRow ? 0 : 24, 190, 20);
        var result = Structured([first, second]);
        result.Regions[0].BlockType = "TEXT";
        result.OcrContents = [Box(first.Text, 0, 0, 130, 20), second];

        foreach (var mode in new[] { LayoutAnalysisMode.Auto, LayoutAnalysisMode.Smart })
        {
            var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(result, mode);
            Assert.Equal(result.OcrContents, blocks.Select(block => Assert.Single(block.SourceContents)));
            Assert.Equal([first.Text, second.Text], blocks.Select(block => block.Text));
        }

        var provider = Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Provider));
        Assert.Equal([first, second], provider.SourceContents);
        Assert.Equal(OcrBreakType.None, result.OcrContents[0].BreakAfter);

        first.BreakAfter = OcrBreakType.None;
        result.OcrContents[0].BreakAfter = OcrBreakType.LineBreak;
        var fromFlat = OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Auto);
        Assert.Equal(result.OcrContents, fromFlat.Select(block => Assert.Single(block.SourceContents)));
    }

    [Theory]
    [InlineData(LayoutAnalysisMode.Smart)]
    [InlineData(LayoutAnalysisMode.Auto)]
    public void HardBreakInsideWordBoxesPreservesOriginalWords(LayoutAnalysisMode mode)
    {
        var open = Box("Open", 0, 0, 42, 20);
        var save = Box("Save", 46, 0, 42, 20);
        open.BreakAfter = OcrBreakType.LineBreak;
        var line = Box("Open Save", 0, 0, 88, 20);
        line.Words = [open, save];
        var result = Structured([line]);

        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(result, mode);

        Assert.Equal(["Open", "Save"], blocks.Select(block => block.Text));
        Assert.Equal([open, save], blocks.Select(block => Assert.Single(Assert.Single(block.SourceContents).Words)));
        Assert.Equal(line.Text, Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Provider)).Text);
    }

    [Theory]
    [InlineData("para")]
    [InlineData("para-")]
    public void ExplicitWrapAndHyphenPreserveContinuationAndWordSources(string fragment)
    {
        var start = Box("First", 0, 0, 48, 20);
        start.BreakAfter = OcrBreakType.LineWrap;
        var middle = Box(fragment, 0, 32, 48, 20);
        middle.BreakAfter = OcrBreakType.Hyphen;
        var end = Box("graph", 0, 64, 54, 20);
        var result = Structured([start, middle, end]);

        foreach (var mode in new[] { LayoutAnalysisMode.Auto, LayoutAnalysisMode.Smart, LayoutAnalysisMode.Provider })
        {
            var block = Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(result, mode));
            Assert.Equal("First paragraph", block.Text);
            Assert.Equal([start, middle, end], block.SourceContents);
            Assert.Equal([0f, 32f, 64f], block.LineBoxPoints.Select(points => points[0].Y));
        }
        Assert.Equal(fragment, middle.Text);
    }

    [Fact]
    public void IsolatedLastLineJoinsTheBodyAbove()
    {
        var lines = AnalyzeSmart(
            Box("We reviewed it", 0, 0, 150, 20),
            Box("and signed it", 0, 24, 132, 20),
            Box("yesterday", 0, 52, 110, 20));

        Assert.Equal("We reviewed it and signed it yesterday", Assert.Single(lines).Text);
    }

    [Fact]
    public void IsolatedIndentedFirstLineJoinsTheBodyBelow()
    {
        var lines = AnalyzeSmart(
            Box("Possible", 12, 0, 108, 20),
            Box("changes are", 0, 28, 120, 20),
            Box("listed below", 0, 52, 130, 20));

        Assert.Equal("Possible changes are listed below", Assert.Single(lines).Text);
    }

    [Fact]
    public void IsolatedLineWithTwoPlausibleNeighborsDoesNotBridgeParagraphs()
    {
        var lines = AnalyzeSmart(
            Box("We reviewed it", 0, 0, 150, 20),
            Box("and signed it", 0, 24, 132, 20),
            Box("yesterday", 0, 52, 110, 20),
            Box("changes were", 0, 80, 120, 20),
            Box("listed below", 0, 104, 130, 20));

        Assert.Equal(["We reviewed it and signed it", "yesterday", "changes were listed below"],
            lines.Select(line => line.Text));
    }

    [Fact]
    public void IsolatedLineCannotCrossAHardBreakOrSentenceEnding()
    {
        var first = Box("We reviewed it", 0, 0, 150, 20);
        var second = Box("and signed it", 0, 24, 132, 20);
        var last = Box("yesterday", 0, 52, 110, 20);
        second.BreakAfter = OcrBreakType.LineBreak;
        Assert.Equal(["We reviewed it and signed it", "yesterday"],
            AnalyzeSmart(first, second, last).Select(line => line.Text));

        second.BreakAfter = OcrBreakType.None;
        second.Text += ".";
        Assert.Equal(["We reviewed it and signed it.", "yesterday"],
            AnalyzeSmart(first, second, last).Select(line => line.Text));
    }

    [Fact]
    public void ShortEnglishMenuItemsStaySeparateInATightColumn()
    {
        var menu = AnalyzeSmart(Box("File", 0, 0, 32, 20), Box("Edit", 0, 24, 32, 20), Box("View", 0, 48, 40, 20));
        Assert.Equal(["File", "Edit", "View"], menu.Select(line => line.Text));
    }

    [Fact]
    public void IsolatedHeadingDoesNotJoinAnAlignedBodyOfSmallerType()
    {
        var lines = AnalyzeSmart(
            Box("Account Settings", 0, 0, 220, 32),
            Box("Manage your profile details", 0, 36, 230, 20));

        Assert.Equal(["Account Settings", "Manage your profile details"], lines.Select(line => line.Text));
    }

    [Fact]
    public void TallerShortHeadingWithinTheBodySplitsBothEdgesWithoutReorderingSources()
    {
        OcrContent[] lines =
        [
            Box("Opening paragraph", 0, 0, 210, 20),
            Box("continues here", 0, 24, 200, 20),
            Box("Other topics", 0, 48, 120, 28),
            Box("Opening paragraph", 0, 80, 210, 20),
            Box("continues here", 0, 104, 200, 20)
        ];

        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(lines.Reverse().ToList(), LayoutAnalysisMode.Smart);

        Assert.Equal([2, 1, 2], blocks.Select(block => block.LineBoxPoints.Count));
        Assert.Equal(lines, blocks.SelectMany(block => block.SourceContents));
        Assert.Equal([0, 1, 0, 0, 1], blocks.SelectMany(block => block.SourceLineIndices));
    }
}
