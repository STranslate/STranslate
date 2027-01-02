using STranslate.Core;
using STranslate.Plugin;
using System.Reflection;
using System.Text.Json;
using Baidu = STranslate.Plugin.Ocr.Baidu;
using Tencent = STranslate.Plugin.Ocr.Tencent;
using WeChat = STranslate.Plugin.Ocr.WeChatBuiltIn;
using ServiceProxy = STranslate.Tests.OpenAIModelDiscoveryTests.ServiceProxy;

namespace STranslate.Tests;

public class OcrProviderStructureTests
{
    [Fact]
    public async Task GoogleRestoresLineBreaksAndReusesOriginalWordCoordinates()
    {
        var origin = new { vertices = new object[] { new { }, new { x = 14 }, new { x = 14, y = 10 }, new { y = 10 } } };
        string[] text = ["We", "read", "the", "para", "graph", "today"];
        object[] boxes = [origin, Box(18, 0), Box(42, 0), Box(0, 14), Box(0, 28), Box(0, 42)];
        var annotations = text.Select((description, i) => new { description, boundingPoly = boxes[i] });
        var paragraph = new
        {
            boundingBox = Box(0, 0, 62, 52),
            words = new[]
            {
                Word("We", Box(1, 0, 14), "SPACE"), Word("read", boxes[1], "SURE_SPACE"),
                Word("the", boxes[2], "EOL_SURE_SPACE"), Word("para", boxes[3], "HYPHEN"),
                Word("graph", boxes[4], "EOL_SURE_SPACE"), Word("today", boxes[5], "LINE_BREAK")
            }
        };
        var result = await GoogleAsync(new
        {
            textAnnotations = new object[] { new { description = "整图文本" } }.Concat(annotations),
            fullTextAnnotation = new { pages = new[] { new { blocks = new[] { new { paragraphs = new[] { paragraph } } } } } }
        });

        var block = Assert.Single(Analyze(result));
        Assert.Equal(text, result.OcrContents.Select(word => word.Text));
        Assert.Equal(string.Join(Environment.NewLine, text), result.Text);
        Assert.Equal(OcrLayoutSource.Provider, block.Source);
        Assert.Equal("We read the paragraph today", block.Text);
        Assert.Equal(["We read the", "para-", "graph", "today"], block.SourceContents.Select(line => line.Text));
        Assert.Equal(result.OcrContents, block.SourceContents.SelectMany(line => line.Words));
        Assert.Equal([OcrBreakType.Space, OcrBreakType.SureSpace, OcrBreakType.LineWrap,
            OcrBreakType.Hyphen, OcrBreakType.LineWrap, OcrBreakType.LineBreak],
            result.OcrContents.Select(word => word.BreakAfter));
        Assert.Equal(OcrBreakType.Hyphen, block.SourceContents[1].BreakAfter);
        Assert.Equal(4, result.OcrContents[0].BoxPoints.Count);
        Assert.Equal((0f, 0f), (block.LineBoxPoints[0][0].X, block.LineBoxPoints[0][0].Y));
        Assert.Equal((62f, 10f), (block.LineBoxPoints[0][2].X, block.LineBoxPoints[0][2].Y));
        Assert.Equal([0f, 14f, 28f, 42f], block.LineBoxPoints.Select(points => points[0].Y));
        Assert.Equal(text, OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.NoMerge).Select(word => word.Text));
    }

    [Fact]
    public async Task GoogleKeepsRotatedRepeatedWordsAndSeparateConfidenceLevels()
    {
        var result = await GoogleJsonAsync("""
            {"responses":[{"fullTextAnnotation":{"pages":[{"blocks":[
              {"blockType":"TABLE","confidence":0.8,"paragraphs":[{"confidence":0.9,"words":[
                {"confidence":0.3,"symbols":[{"text":"X"}],
                 "boundingBox":{"vertices":[{"x":30},{"x":30,"y":10},{"x":20,"y":10},{"x":20}]}},
                {"confidence":0.7,"symbols":[{"text":"X","property":{"detectedBreak":{"type":"SPACE","isPrefix":true}}}],
                 "boundingBox":{"vertices":[{"x":30,"y":12},{"x":30,"y":22},{"x":20,"y":22},{"x":20,"y":12}]}}
              ]}]}
            ]}]}}]}
            """);

        var region = Assert.Single(result.Regions);
        Assert.Equal("TABLE", region.BlockType);
        Assert.Equal(0.8f, region.RecognitionConfidence);
        var paragraph = Assert.Single(region.Paragraphs);
        Assert.Equal(0.9f, paragraph.RecognitionConfidence);
        var line = Assert.Single(paragraph.Lines);
        Assert.Equal("X X", line.Text);
        Assert.Null(line.RecognitionConfidence);
        Assert.Equal([0.3f, 0.7f], result.OcrContents.Select(word => word.RecognitionConfidence));
        Assert.Equal(OcrBreakType.Space, line.Words[0].BreakAfter);
        Assert.Equal([30f, 30f, 20f, 20f], line.BoxPoints.Select(p => p.X));
        Assert.Equal([0f, 22f, 22f, 0f], line.BoxPoints.Select(p => p.Y));
        Assert.Equal(1, Assert.Single(Analyze(result)).Confidence);
    }

    [Fact]
    public async Task GoogleHierarchyOnlyKeepsPagesBlocksParagraphsAndSymbolBoxes()
    {
        var result = await GoogleJsonAsync("""
            {"responses":[{"fullTextAnnotation":{"pages":[
              {"blocks":[{"paragraphs":[
                {"words":[{"symbols":[{"text":"甲","boundingBox":{"normalizedVertices":[{},{"x":0.25},{"x":0.25,"y":0.25},{"y":0.25}]}}]},
                          {"symbols":[{"text":"乙","property":{"detectedBreak":{"type":"EOL_SURE_SPACE","isPrefix":true}}}],
                           "boundingBox":{"vertices":[{"y":30},{"x":50,"y":30},{"x":50,"y":55},{"y":55}]}}]},
                {"words":[{"symbols":[{"text":"丙"}],"boundingBox":{"vertices":[{"y":60},{"x":50,"y":60},{"x":50,"y":85},{"y":85}]}}]}
              ]}]},
              {"blocks":[{}, {"paragraphs":[{"words":[{"symbols":[{"text":"丁"}],
                "boundingBox":{"vertices":[{"x":80,"y":10},{"x":80,"y":30},{"x":70,"y":30},{"x":70,"y":10}]}}]}]}]}
            ]}}]}
            """);

        var blocks = Analyze(result);
        Assert.Equal([2, 1], result.Regions.Select(region => region.Paragraphs.Count));
        Assert.Equal(["甲", "乙", "丙", "丁"], result.OcrContents.Select(word => word.Text));
        Assert.Equal(["甲乙", "丙", "丁"], blocks.Select(block => block.Text));
        Assert.Equal(2, blocks[0].LineBoxPoints.Count);
        var first = blocks[0].LineBoxPoints[0];
        Assert.Equal((50f, 25f), (first[2].X, first[2].Y));
        Assert.Equal([80f, 80f, 70f, 70f], blocks[2].LineBoxPoints[0].Select(point => point.X));
    }

    [Fact]
    public async Task GoogleGatewayFallsBackLocallyOnDifferentTokenizationAndBrokenCoordinates()
    {
        var result = await GoogleAsync(new
        {
            textAnnotations = new object[]
            {
                new { description = "整图文本" }, new { description = "首行", boundingPoly = Box(0, 0) },
                new { description = "合并词", boundingPoly = Box(0, 20) },
                new { description = "尾注", boundingPoly = new { vertices = new[] { new { x = 2 } } } }
            },
            fullTextAnnotation = new { pages = new[] { new { blocks = new[] { new { paragraphs = new object[]
            {
                new { words = new[] { Word("首行", Box(0, 0)) } },
                new { words = new[] { Word("合并", Box(0, 20, 10)), Word("词", Box(10, 20, 10)) } },
                new { words = new[] { Word("独立行", Box(0, 40)) } },
                new { words = "invalid" }
            } } } } } }
        });

        var blocks = Analyze(result);
        Assert.Equal(["首行", "合并词", "尾注"], result.OcrContents.Select(content => content.Text));
        Assert.Empty(result.OcrContents[2].BoxPoints);
        Assert.Equal(OcrLayoutSource.Provider, blocks[0].Source);
        Assert.Equal(OcrLayoutSource.Smart, blocks[1].Source);
        Assert.Equal(["首行", "合并词", "尾注", "独立行"], blocks.Select(block => block.Text));
    }

    [Fact]
    public async Task GoogleOnlyParagraphBoxSurvivesHostProjection()
    {
        var result = await GoogleJsonAsync("""
            {"responses":[{"fullTextAnnotation":{"pages":[{"blocks":[{"paragraphs":[{
              "boundingBox":{"vertices":[{},{"x":90},{"x":90,"y":40},{"y":40}]},
              "words":[{"property":{"detectedBreak":{"type":"EOL_SURE_SPACE"}},"symbols":[{"text":"首行"}]},
                       {"symbols":[{"text":"尾行"}]}]
            }]}]}]}}]}
            """);

        var block = Assert.Single(Analyze(result));
        Assert.Equal("首行尾行", block.Text);
        Assert.Equal(2, block.SourceContents.Count);
        Assert.Empty(block.LineBoxPoints);
        Assert.Equal(90f, block.BoxPoints[2].X);
    }

    [Fact]
    public async Task GoogleUsesVisibleEnglishSpacesAndSeparatesExplicitParagraphBreaks()
    {
        var source = new
        {
            boundingBox = Box(0, 0, 100, 40),
            words = new[]
            {
                Word("Hello", Box(0, 0)), Word("world", Box(24, 0)), Word("!", Box(47, 0), "LINE_BREAK"),
                Word("中", Box(0, 14)), Word("文", Box(24, 14), "LINE_BREAK"), Word("Fin", Box(0, 28))
            }
        };
        var result = await GoogleAsync(new
        {
            fullTextAnnotation = new { pages = new[] { new { blocks = new[] { new { paragraphs = new[] { source } } } } } }
        });

        var blocks = Analyze(result);
        Assert.Equal(["Hello world!", "中文", "Fin"], blocks.Select(block => block.Text));
        Assert.All(blocks, block => Assert.Equal(OcrLayoutSource.Provider, block.Source));
        Assert.Equal([0f, 14f, 28f], blocks.Select(block => block.BoxPoints[0].Y));
    }

    [Fact]
    public async Task GoogleDoesNotRepeatUnlocatedFlatWordsAsAnExtraLine()
    {
        var result = await GoogleJsonAsync("""
            {"responses":[{"textAnnotations":[{"description":"A B"},{"description":"A"},{"description":"B"}],
              "fullTextAnnotation":{"pages":[{"blocks":[{"paragraphs":[{"words":[
                {"symbols":[{"text":"A","property":{"detectedBreak":{"type":"SPACE"}}}]},
                {"symbols":[{"text":"B"}]}
              ]}]}]}]}}]}
            """);

        Assert.Equal(["A", "B"], Analyze(result).Select(block => block.Text));
    }

    [Fact]
    public async Task GoogleConflictingParagraphDoesNotInvalidateFollowingHyphenatedText()
    {
        var result = await GoogleJsonAsync("""
            {"responses":[{"textAnnotations":[{},
              {"description":"原词","boundingPoly":{"vertices":[{},{"x":20},{"x":20,"y":10},{"y":10}]}},
              {"description":"dis-","boundingPoly":{"vertices":[{"y":20},{"x":20,"y":20},{"x":20,"y":30},{"y":30}]}},
              {"description":"play","boundingPoly":{"vertices":[{"y":34},{"x":20,"y":34},{"x":20,"y":44},{"y":44}]}}
            ],"fullTextAnnotation":{"pages":[{"blocks":[{"paragraphs":[{"words":[
              {"symbols":[{"text":"异文","property":{"detectedBreak":{"type":"LINE_BREAK"}}}]},
              {"symbols":[{"text":"dis","property":{"detectedBreak":{"type":"HYPHEN"}}}]},
              {"symbols":[{"text":"play"}]}
            ]}]}]}]}}]}
            """);

        var blocks = Analyze(result);
        Assert.Equal(["原词", "display"], blocks.Select(block => block.Text));
        Assert.Equal(OcrLayoutSource.Provider, blocks[1].Source);
        Assert.Equal("dis-", blocks[1].SourceContents[0].Text);
        Assert.Same(result.OcrContents[1], Assert.Single(blocks[1].SourceContents[0].Words));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("broken")]
    [InlineData("{}")]
    [InlineData("{\"Parag\":{\"ParagNo\":-1}}")]
    [InlineData("{\"Parag\":{\"ParagNo\":\"abc\"}}")]
    public async Task TencentKeepsUnnumberedLineBetweenRunsOfSameParagraph(string? gap)
    {
        const string zero = """{"Parag":{"ParagNo":0}}""";
        const string quoted = """{"Parag":{"ParagNo":"0"}}""";
        var result = await TencentAsync(Detections(
            Detection("开头", 0, 0, zero), Detection("续行", 0, 14, quoted),
            Detection("独立", 0, 28, gap), Detection("尾行", 0, 42, zero)));

        var blocks = Analyze(result);
        Assert.Equal(["开头", "续行", "独立", "尾行"], result.OcrContents.Select(line => line.Text));
        Assert.Equal(["开头续行", "独立", "尾行"], blocks.Select(block => block.Text));
        Assert.Equal([OcrLayoutSource.Provider, OcrLayoutSource.Smart, OcrLayoutSource.Provider],
            blocks.Select(block => block.Source));
        Assert.Equal(result.OcrContents, blocks.SelectMany(block => block.SourceContents));
        Assert.Equal(14f, blocks[0].LineBoxPoints[1][0].Y);
    }

    [Fact]
    public async Task TencentAutoRejectsCrossColumnParagraphAndKeepsOtherGroups()
    {
        const string first = """{"Parag":{"ParagNo":3}}""";
        const string second = """{"Parag":{"ParagNo":4}}""";
        var result = await TencentAsync(Detections(
            Detection("左栏", 0, 0, first), Detection("右栏", 140, 0, first),
            Detection("下段", 0, 40, second), Detection("续行", 0, 54, second)));

        var blocks = Analyze(result);
        Assert.Equal(["左栏", "右栏", "下段续行"], blocks.Select(block => block.Text));
        Assert.Equal(OcrLayoutSource.Provider, blocks[2].Source);
    }

    [Fact]
    public async Task TencentAccurateKeepsFlatOutputEvenWithBasicParagraphMetadata()
    {
        const string paragraph = """{"Parag":{"ParagNo":2}}""";
        var result = await TencentAsync(Detections(Detection("首行", 0, 0, paragraph), Detection("末行", 0, 15, paragraph)),
            Tencent.TencentOCRAction.GeneralAccurateOCR);

        Utilities.PrepareOcrResult(result);
        Assert.Empty(result.Regions);
        Assert.Equal($"首行{Environment.NewLine}末行", result.Text);
        Assert.Equal(4, result.OcrContents[0].BoxPoints.Count);
    }

    [Fact]
    public async Task TencentUsesOnlyMatchingOriginalWordCoordinatesAndNormalizesConfidence()
    {
        var result = await TencentAsync("""
            {"Response":{"Language":"zh","TextDetections":[
              {"DetectedText":"同同","Confidence":97,"AdvancedInfo":"{\"Parag\":{\"ParagNo\":0}}",
               "Polygon":[{"X":0,"Y":0},{"X":25,"Y":0},{"X":25,"Y":10},{"X":0,"Y":10}],
               "Words":[{"Character":"同","Confidence":0},{"Character":"同","Confidence":99}],
               "WordCoordPoint":[
                 {"WordCoordinate":[{"X":0,"Y":0},{"X":10,"Y":0},{"X":10,"Y":10},{"X":0,"Y":10}]},
                 {"WordCoordinate":[{"X":15,"Y":0},{"X":25,"Y":0},{"X":25,"Y":10},{"X":15,"Y":10}]}]},
              {"DetectedText":"保留原文","Confidence":101,"Polygon":[null],
               "ItemPolygon":{"X":0,"Y":5,"Width":12,"Height":3},
               "Words":[{"Character":"保","Confidence":"bad"},{"Character":"留"}],
               "WordCoordPoint":[{"WordCoordinate":[{"X":0,"Y":0},{"X":10,"Y":0},{"X":10,"Y":10},{"X":0,"Y":10}]}]}
            ]}}
            """);

        var first = result.OcrContents[0];
        Assert.Equal("zh", result.Language);
        Assert.Same(first, result.Regions[0].Paragraphs[0].Lines[0]);
        Assert.Equal(0.97f, first.RecognitionConfidence);
        Assert.Equal([0f, 0.99f], first.Words.Select(word => word.RecognitionConfidence));
        Assert.Equal([0f, 15f], first.Words.Select(word => word.BoxPoints[0].X));
        var second = result.OcrContents[1];
        Assert.Null(second.RecognitionConfidence);
        Assert.Empty(second.BoxPoints);
        Assert.All(second.Words, word => Assert.Empty(word.BoxPoints));
        Assert.Equal(["同同", "保留原文"], Analyze(result).Select(block => block.Text));
    }

    [Fact]
    public void WeChatReadsDecodedRpcWordsAndFallsBackToTheOriginalRectangleForBrokenPolygons()
    {
        var rpc = WeChatOcr.ParseOcrResult.ParseJson("""
            {"ocrResult":{"singleResult":[
              {"singleStrUtf8":"5Lit5paH","singleRate":0.9375,"left":0,"top":0,"right":22,"bottom":14,
               "singlePos":{"pos":[{"x":2},{"x":22,"y":4},{"x":20,"y":14},{"y":10}]},
               "oneResult":[{"oneStrUtf8":"5Lit","onePos":{"pos":[{"x":2},{"x":12,"y":2},{"x":10,"y":12},{"y":10}]}}]},
              {"singleStrUtf8":"5Lit5paH","singleRate":2,"left":0,"top":0,"right":18,"bottom":10,
               "singlePos":{"pos":[{},{"x":9,"y":1},{"x":9,"y":1},{"y":10}]},
               "oneResult":[{"oneStrUtf8":"5Lit","onePos":{"pos":[{}]}}]},
              {"singleStrUtf8":"5Lit","singlePos":{"pos":[{}]}}
            ]}}
            """);
        var result = WeChat.Main.ParseResponse(rpc);
        Assert.Equal(["中文", "中文", "中"], result.OcrContents.Select(line => line.Text));
        var first = result.OcrContents[0];
        Assert.Equal(0.9375f, first.RecognitionConfidence);
        Assert.Equal([2f, 22f, 20f, 0f], first.BoxPoints.Select(point => point.X));
        var word = Assert.Single(first.Words);
        Assert.Equal("中", word.Text);
        Assert.Equal(12f, word.BoxPoints[1].X);
        var second = result.OcrContents[1];
        Assert.Null(second.RecognitionConfidence);
        Assert.Equal([0f, 18f, 18f, 0f], second.BoxPoints.Select(point => point.X));
        Assert.Empty(Assert.Single(second.Words).BoxPoints);
        Assert.Empty(result.OcrContents[2].BoxPoints);
        Assert.Empty(result.Regions);
    }

    [Fact]
    public async Task WeChatAlreadyCancelledRequestDoesNotStartRecognition()
    {
        using var plugin = new WeChat.Main();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plugin.RecognizeAsync(new OcrRequest([], LangEnum.Auto), new CancellationToken(true)));
    }

    [Fact]
    public async Task BaiduRetainsTheOriginAndSharesLinesBetweenFlatAndParagraphOutput()
    {
        var http = DispatchProxy.Create<IHttpService, ServiceProxy>();
        ((ServiceProxy)(object)http).Handler = (method, _) => Task.FromResult(method.Name switch
        {
            nameof(IHttpService.PostAsync) => """{"access_token":"test"}""",
            nameof(IHttpService.PostFormAsync) => """
                {"words_result":[{"words":"原点","location":{"left":0,"top":0,"width":25,"height":10}}],
                 "paragraphs_result":[{"words_result_idx":[0]}]}
                """,
            _ => throw new NotSupportedException(method.Name)
        });
        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, _) => method.Name switch
        {
            "get_HttpService" => http,
            nameof(IPluginContext.LoadSettingStorage) => new Baidu.Settings(),
            _ => throw new NotSupportedException(method.Name)
        };
        using var plugin = new Baidu.Main();
        plugin.Init(context);
        var result = await plugin.RecognizeAsync(new OcrRequest([1], LangEnum.Auto), default);
        var line = Assert.Single(result.OcrContents);
        Assert.Same(line, result.Regions[0].Paragraphs[0].Lines[0]);
        Assert.Equal([0f, 25f, 25f, 0f], line.BoxPoints.Select(point => point.X));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"Response\":{\"Error\":{\"Code\":\"FailedOperation.ImageDecodeFailed\",\"Message\":\"private-data\"}}}", true)]
    [InlineData("{\"Response\":{\"Error\":{\"Code\":\"private-data\",\"Message\":\"private-data\"}}}", false)]
    public async Task TencentReturnsOnlySafeErrorCode(string response, bool hasCode)
    {
        var result = await TencentAsync(response);
        Assert.False(result.IsSuccess);
        Assert.Equal(hasCode, result.ErrorMessage.Contains("FailedOperation.ImageDecodeFailed"));
        Assert.DoesNotContain("private-data", result.ErrorMessage);
    }

    private static List<OcrLayoutBlock> Analyze(OcrResult result)
    {
        Assert.True(result.IsSuccess);
        Utilities.PrepareOcrResult(result);
        return OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Auto);
    }

    private static object Box(int x, int y, int width = 20, int height = 10) => new
    {
        vertices = new[] { new { x, y }, new { x = x + width, y }, new { x = x + width, y = y + height }, new { x, y = y + height } }
    };

    private static object Word(string text, object boundingBox, string? after = null) => new
    {
        boundingBox,
        symbols = text.Select((letter, index) => new
        {
            text = letter.ToString(),
            property = index == text.Length - 1 ? new { detectedBreak = new { type = after } } : null
        })
    };

    private static Task<OcrResult> GoogleAsync(object response) =>
        GoogleJsonAsync(JsonSerializer.Serialize(new { responses = new[] { response } }));

    private static async Task<OcrResult> GoogleJsonAsync(string response)
    {
        using var plugin = GoogleOcrFixture.CreatePlugin(Http(response));
        return await plugin.RecognizeAsync(new OcrRequest([1], LangEnum.Auto, 200, 100));
    }

    private static object Detection(string text, int x, int y, string? info) => new
    {
        DetectedText = text,
        Polygon = new[] { new { X = x, Y = y }, new { X = x + 40, Y = y },
            new { X = x + 40, Y = y + 10 }, new { X = x, Y = y + 10 } },
        AdvancedInfo = info
    };

    private static string Detections(params object[] items) =>
        JsonSerializer.Serialize(new { Response = new { TextDetections = items } });

    private static async Task<OcrResult> TencentAsync(string response,
        Tencent.TencentOCRAction action = Tencent.TencentOCRAction.GeneralBasicOCR)
    {
        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, _) => method.Name switch
        {
            "get_HttpService" => Http(response),
            nameof(IPluginContext.LoadSettingStorage) => new Tencent.Settings { Action = action },
            _ => throw new NotSupportedException(method.Name)
        };
        using var plugin = new Tencent.Main();
        plugin.Init(context);
        return await plugin.RecognizeAsync(new OcrRequest([1], LangEnum.Auto, 200, 100), default);
    }

    private static IHttpService Http(string response)
    {
        var http = DispatchProxy.Create<IHttpService, ServiceProxy>();
        ((ServiceProxy)(object)http).Handler = (method, _) => method.Name == nameof(IHttpService.PostAsync)
            ? Task.FromResult(response) : throw new NotSupportedException(method.Name);
        return http;
    }
}
