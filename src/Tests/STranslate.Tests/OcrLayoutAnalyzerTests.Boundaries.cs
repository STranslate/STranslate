using STranslate.Core;
using STranslate.Plugin;


namespace STranslate.Tests;

public partial class OcrLayoutAnalyzerTests
{
    [Theory]
    [InlineData(1f, false)]
    [InlineData(0.0025f, true)]
    public void SmartRestartsColumnsAtEachFullWidthHeading(float scale, bool upsideDown)
    {
        OcrContent[][] expected =
        [
            [Box("First heading across both columns", 0, 0, 520, 20)],
            [Box("Left column starts here", 0, 24, 200, 20), Box("and continues below", 0, 48, 180, 20)],
            [Box("Right column starts here", 300, 24, 220, 20), Box("with its own text", 300, 48, 210, 20)],
            [Box("Second heading across both columns", 0, 72, 520, 20)],
            [Box("New left column starts", 0, 96, 240, 20), Box("and continues below", 0, 120, 230, 20)],
            [Box("New right column starts", 320, 96, 200, 20), Box("with its own text", 320, 120, 190, 20)]
        ];
        var lines = expected.SelectMany(block => block).ToArray();
        foreach (var point in lines.SelectMany(line => line.BoxPoints))
        {
            point.X = (upsideDown ? 600 - point.X : point.X) * scale;
            point.Y = (upsideDown ? 200 - point.Y : point.Y) * scale;
        }

        foreach (var input in new[] { lines, lines.Reverse().ToArray() })
        {
            var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(input, LayoutAnalysisMode.Smart);
            Assert.Equal(expected.Length, blocks.Count);
            for (var i = 0; i < blocks.Count; i++)
                Assert.Equal(expected[i], blocks[i].SourceContents);
        }
    }

    [Fact]
    public void SmartFinishesNestedColumnsAndTheirFooterBeforeTheSidebar()
    {
        var heading = Box("Main column heading", 0, 0, 510, 20);
        var left = Box("Left part of main text", 0, 24, 210, 20);
        var right = Box("Right part of main text", 290, 24, 220, 20);
        var footer = Box("Main column footer", 0, 48, 510, 20);
        var sidebar = Box("Sidebar starts at the top", 620, 0, 240, 20);
        var continuation = Box("and continues in place", 620, 24, 215, 20);

        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks([sidebar, heading, right, continuation, left, footer],
            LayoutAnalysisMode.Smart);

        Assert.Equal([heading, left, right, footer, sidebar, continuation], blocks.SelectMany(block => block.SourceContents));
        Assert.Equal(5, blocks.Count);
        Assert.Equal([sidebar, continuation], blocks[^1].SourceContents);
    }

    [Theory]
    [InlineData(LayoutAnalysisMode.Auto)]
    [InlineData(LayoutAnalysisMode.Smart)]
    public void CompleteWordBoxesRecoverColumnsAndPreserveOriginalText(LayoutAnalysisMode mode)
    {
        var line = Box("Open   file   Save file", 0, 0, 200, 20);
        line.Words = [Box("Open", 0, 0, 40, 20), Box("file", 48, 0, 32, 20),
            Box("Save", 120, 0, 40, 20), Box("file", 168, 0, 32, 20)];
        var result = Structured([line]);
        if (mode == LayoutAnalysisMode.Auto)
            result.OcrContents = [Box(line.Text, 0, 0, 200, 20)];

        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(result, mode);

        Assert.Equal(["Open   file", "Save file"], blocks.Select(block => block.Text));
        Assert.Equal([0, 120], blocks.Select(block => block.BoxPoints[0].X));
        Assert.Equal("Open   file   Save file", line.Text);
        Assert.Equal(4, line.Words.Count);
        Assert.Equal(line.Text, Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Provider)).Text);
        Assert.Equal(line.Text, Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.NoMerge)).Text);

        result.OcrContents = [.. line.Words];
        var fromWords = OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Auto);
        Assert.Equal(["Open   file", "Save file"], fromWords.Select(block => block.Text));
    }

    [Fact]
    public void DenseColumnsOfShortLinesDoNotBecomeASparseTableBySkippingRows()
    {
        var rows = Enumerable.Range(0, 6).SelectMany(i => new[]
        {
            Box("the left column", 0, 24 * i, 200, 20),
            Box("the right column", 300, 24 * i, 200, 20)
        }).ToArray();

        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(rows, LayoutAnalysisMode.Smart);

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, block => Assert.Equal(6, block.SourceContents.Count));
    }

    [Theory]
    [InlineData(115)]
    [InlineData(128)]
    public void TableRegionWithSeveralCellsInOneParagraphRespectsTheNarrowColumnGap(int secondColumn)
    {
        var result = Structured([
            Box("Account", 0, 0, 100, 20), Box("Sales", secondColumn, 0, 64, 20),
            Box("January", 0, 24, 100, 20), Box("20,340", secondColumn, 24, 64, 20)
        ]);
        result.Regions[0].BlockType = "TABLE";

        foreach (var mode in new[] { LayoutAnalysisMode.Auto, LayoutAnalysisMode.Smart })
        {
            var cells = OcrLayoutAnalyzer.AnalyzeBlocks(result, mode);
            Assert.Equal(["Account", "January", "Sales", "20,340"], cells.Select(cell => cell.Text));
        }
        Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Provider));
    }

    [Theory]
    [InlineData(LayoutAnalysisMode.Auto)]
    [InlineData(LayoutAnalysisMode.Smart)]
    public void RepeatedGapsInRotatedWordBoxesKeepBothOccurrencesAndSpaces(LayoutAnalysisMode mode)
    {
        var rows = new[] { 100, 72 }.Select(x =>
        {
            var row = Box("total   total   amount", x, 0, 20, 202);
            row.Words = [Box("total", x, 0, 20, 46), Box("total", x, 52, 20, 60), Box("amount", x, 132, 20, 70)];
            foreach (var content in row.Words.Append(row))
                content.BoxPoints = [content.BoxPoints[1], content.BoxPoints[2], content.BoxPoints[3], content.BoxPoints[0]];
            return row;
        }).ToArray();
        var result = Structured(rows);
        if (mode == LayoutAnalysisMode.Auto)
            result.OcrContents = rows.SelectMany(row => row.Words).ToList();

        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(result, mode);

        Assert.Equal(["total   total", "total   total", "amount", "amount"], blocks.Select(block => block.Text));
        Assert.Equal(rows[0].Words.Take(2), Assert.Single(blocks[0].SourceContents).Words);
        Assert.Equal(120, blocks[0].BoxPoints[0].X);
        Assert.Equal(112, blocks[0].BoxPoints[1].Y);
    }

    [Theory]
    [InlineData("Open file Save")]
    [InlineData("Open, Save")]
    [InlineData("Open Save!")]
    public void IncompleteWordsCannotDiscardUnmatchedText(string text)
    {
        var line = Box(text, 0, 0, 200, 20);
        line.Words = [Box("Open", 0, 0, 40, 20), Box("Save", 160, 0, 40, 20)];
        foreach (var mode in new[] { LayoutAnalysisMode.Auto, LayoutAnalysisMode.Smart })
        {
            var block = Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(Structured([line]), mode));
            Assert.Same(line, Assert.Single(block.SourceContents));
            Assert.Equal(text, block.Text);
        }
    }
}
