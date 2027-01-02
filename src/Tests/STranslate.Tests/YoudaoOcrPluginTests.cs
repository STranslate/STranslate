using STranslate.Core;
using STranslate.Plugin.Ocr.Youdao;

namespace STranslate.Tests;

public class YoudaoOcrPluginTests
{
    [Fact]
    public void RegionsPreserveParagraphsDirectionsAndWordOrderWithoutChangingOrdinaryText()
    {
        var result = Main.ParseResponse("""
            { "errorCode":"0", "Result": { "regions":[
                {"dir":"h","boundingBox":"0,0,44,0,44,25,0,25","lines":[
                    {"text":"重复重复","boundingBox":"0,0,44,0,44,10,0,10","words":[
                      {"word":"重复","boundingBox":"0,0,20,0,20,10,0,10"},
                      {"word":"重复","boundingBox":"24,0,44,0,44,10,24,10"}]},
                    {"text":"尾行","boundingBox":"0,14,25,14,25,24,0,24","words":[
                      {"word":"尾","boundingBox":"0,0,0,0,0,0,0,0"},null,{}]}]},
                {"dir":"v","lines":[{"text":"AB","boundingBox":"50,0,60,0,60,15,50,15"}]}
            ]}}
            """);

        Assert.Equal(string.Join(Environment.NewLine, "重复重复", "尾行", "AB"), result.Text);
        Assert.Equal(2, result.Regions.Count);
        var paragraph = Assert.Single(result.Regions[0].Paragraphs);
        Assert.Equal(25f, paragraph.BoxPoints[2].Y);
        Assert.Same(result.OcrContents[0], paragraph.Lines[0]);
        Assert.False(paragraph.Lines[0].IsVertical);
        Assert.Equal([0f, 24f], paragraph.Lines[0].Words.Select(word => word.BoxPoints[0].X));
        Assert.Empty(Assert.Single(paragraph.Lines[1].Words).BoxPoints);
        Assert.True(result.OcrContents[2].IsVertical);
        Assert.True(OcrReadingBox.From(result.OcrContents[2]).Baseline.Y > 0);
        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Auto);
        Assert.Equal(["重复重复尾行", "AB"], blocks.Select(block => block.Text));
        Assert.All(blocks, block => Assert.Equal(OcrLayoutSource.Provider, block.Source));
    }

    [Fact]
    public void ParseResponseKeepsAllLinesAcrossRegionsEvenWithIncompleteCoordinates()
    {
        var result = Main.ParseResponse("""
            { "errorCode":"0", "Result": { "regions":[
                {"lines":[
                    {"text":"第一行","boundingBox":"0,0,20,0,20,10,0,10"},
                    {"text":"第二行","boundingBox":"1,2,3,4,?,6,7,8"},
                    {"text":" "},
                    {"text":"第三行","boundingBox":"3,20,21,20,21,30,3,30"}
                ]},
                {},
                {"lines":[{"text":"第四行"}]}
            ]}}
            """);

        Assert.Equal(["第一行", "第二行", "第三行", "第四行"], result.OcrContents.Select(line => line.Text));
        Assert.Equal(4, result.OcrContents[0].BoxPoints.Count);
        Assert.Empty(result.OcrContents[1].BoxPoints);
        Assert.Equal(20, result.OcrContents[2].BoxPoints[0].Y);
        Assert.Empty(result.OcrContents[3].BoxPoints);
        Assert.Equal(result.OcrContents, OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Auto)
            .SelectMany(block => block.SourceContents));
    }
}
