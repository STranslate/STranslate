using STranslate.Core;
using STranslate.Plugin;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Xunit.Abstractions;

namespace STranslate.Tests;

internal static class OcrLayoutReplay
{
    internal sealed record Line(OcrContent Content, int Group, int? Order);

    internal static Dictionary<string, Line[]> Load(string source)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "OcrLayout", source + ".tsv");
        using var reader = File.OpenText(path);
        var header = reader.ReadLine()!.Split('\t');
        var firstPoint = Array.IndexOf(header, "x0");
        var orderColumn = Array.IndexOf(header, "order");
        var pages = new Dictionary<string, List<Line>>();
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            Assert.Equal(header.Length, fields.Length);
            var content = new OcrContent { Text = fields[^1] };
            for (var i = firstPoint; i < firstPoint + 8; i += 2)
                content.BoxPoints.Add(new BoxPoint(Number(i), Number(i + 1)));

            var group = Number(1);
            int? order = orderColumn >= 0 && group >= 0 ? Number(orderColumn) : null;
            if (!pages.TryGetValue(fields[0], out var lines))
                pages.Add(fields[0], lines = []);
            lines.Add(new Line(content, group, order));

            int Number(int index) => int.Parse(fields[index], CultureInfo.InvariantCulture);
        }

        return pages.ToDictionary(page => page.Key, page => page.Value.ToArray());
    }

    internal static Line[][] Analyze(Line[] lines, out TimeSpan elapsed)
    {
        // 分组和阅读顺序只用于评分，整页按 OCR 原始顺序送入分析器。
        var result = new OcrResult { OcrContents = lines.Select(line => line.Content).ToList() };
        var originals = lines.ToDictionary(line => line.Content);
        var texts = lines.Select(line => line.Content.Text).ToArray();
        var start = Stopwatch.GetTimestamp();
        Utilities.PrepareOcrResult(result);
        var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(result, LayoutAnalysisMode.Smart);
        elapsed = Stopwatch.GetElapsedTime(start);

        // 脱敏后多行可能同文，通过原始实例检查每行恰好出现一次。
        var actual = blocks.SelectMany(block => block.SourceContents).ToArray();
        Assert.Equal(lines.Length, actual.Length);
        Assert.Distinct(actual);
        Assert.Equal(texts, lines.Select(line => line.Content.Text));
        return blocks.Select(block => block.SourceContents.Select(content => originals[content]).ToArray()).ToArray();
    }
}

public class OcrLayoutReplayTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("2", 2, 9)]
    [InlineData("3", 2, 7)]
    [InlineData("5_r", 1, 8)]
    public void SmartReadsEachColumnCompletelyBeforeTheNext(string id, int columnCount, int linesPerColumn)
    {
        var page = OcrLayoutReplay.Load("GapTree")[id];
        var blocks = OcrLayoutReplay.Analyze(page, out _)
            .Where(block => block.Any(line => line.Group >= 0)).ToArray();

        Assert.Equal(columnCount, blocks.Length);
        for (var column = 0; column < blocks.Length; column++)
        {
            var expected = page.Where(line => line.Group == column).OrderBy(line => line.Order).ToArray();
            Assert.Equal(linesPerColumn, expected.Length);
            Assert.Equal(expected, blocks[column]);
        }
    }

    [Theory]
    [InlineData(75)]
    [InlineData(74)]
    [InlineData(73)]
    public void SmartKeepsWebParagraphInOrderBesideTallSidebarBox(int height)
    {
        var page = OcrLayoutReplay.Load("GapTree")["5"];
        var sidebar = Assert.Single(page, line => line.Content.BoxPoints[0] is { X: 1359, Y: 307 });
        var points = sidebar.Content.BoxPoints;
        points[2].Y = points[3].Y = points[0].Y + height;
        var expected = page.Where(line => line.Group == 0).OrderBy(line => line.Order).ToArray();

        var blocks = OcrLayoutReplay.Analyze(page, out _);

        Assert.Equal(8, expected.Length);
        Assert.Equal(expected, Assert.Single(blocks, block => block.Any(line => line.Group == 0)));
    }

    [Theory]
    [InlineData(1.0, false)]
    [InlineData(0.5, true)]
    [InlineData(2.0, true)]
    public void SmartKeepsEachWebMenuItemSeparate(double scale, bool crop)
    {
        var page = OcrLayoutReplay.Load("GapTree")["5"];
        var menu = page.Where(line => line.Group > 0).OrderBy(line => line.Group).ToArray();
        Assert.Equal(4, menu.Length);
        if (crop)
            page = CropAndScale(page.Where(line => line.Group > 0), scale);

        var blocks = OcrLayoutReplay.Analyze(page, out _);
        var items = blocks.Where(block => block.Any(line => line.Group > 0));
        Assert.Equal(menu, items.Select(block => Assert.Single(block)));
    }

    [Theory]
    [InlineData(1.0, false)]
    [InlineData(0.5, true)]
    [InlineData(2.0, true)]
    public void SmartSeparatesSidebarActionsAndTitles(double scale, bool crop)
    {
        var page = OcrLayoutReplay.Load("GapTree")["5"];
        // 原图复核得到的折叠菜单，单独核对，保留夹具原有的行对统计口径。
        int[] actionIndices = [47, 51, 55, 62, 65, 69, 74, 78, 82, 86, 90, 95, 99, 102];
        int[] titleIndices = [48, 52, 56, 63, 67, 71, 75, 79, 83, 87, 92, 96, 100, 104];
        var actions = actionIndices.Select(index => page[index]).ToHashSet();
        var titles = titleIndices.Select(index => page[index]).ToHashSet();
        if (crop)
            page = CropAndScale(page.Where((line, index) => actions.Contains(line) || titles.Contains(line) || index == 58), scale);

        var blocks = OcrLayoutReplay.Analyze(page, out _);

        var buttons = blocks.Where(block => block.Any(actions.Contains)).ToArray();
        Assert.Equal(14, buttons.Length);
        Assert.All(buttons, block => Assert.Single(block));
        Assert.Equal(14, blocks.Count(block => block.Any(titles.Contains)));
    }

    private static OcrLayoutReplay.Line[] CropAndScale(IEnumerable<OcrLayoutReplay.Line> lines, double scale)
    {
        var page = lines.ToArray();
        var points = page.SelectMany(line => line.Content.BoxPoints).ToArray();
        var left = points.Min(point => point.X);
        var top = points.Min(point => point.Y);
        foreach (var point in points)
        {
            point.X = (float)((point.X - left) * scale);
            point.Y = (float)((point.Y - top) * scale);
        }
        return page;
    }

    [Theory]
    [InlineData("6")]
    [InlineData("6_r")]
    public void SmartReadsVerticalPoemsRightToLeftWithTitleFirst(string id)
    {
        var page = OcrLayoutReplay.Load("GapTree")[id];
        var blocks = OcrLayoutReplay.Analyze(page, out _);

        Assert.Equal(page.OrderBy(line => line.Group).ThenBy(line => line.Order), blocks.SelectMany(block => block));
        Assert.All(blocks, block => Assert.Single(block.Select(line => line.Group).Distinct()));
        foreach (var poem in page.GroupBy(line => line.Group))
        {
            var body = poem.Where(line => line.Order > 0).OrderBy(line => line.Order);
            var block = Assert.Single(blocks, block => block.Any(line => line.Group == poem.Key && line.Order > 0));
            Assert.Equal(body, block.Where(line => line.Order > 0));
        }
    }

    [Theory]
    // HierText 以优化前的误合并、误拆分数作为回归上限。GapTree 另有逐行核对的标注区。
    [InlineData("HierText-50", 50, 530, 530, 91, 134)]
    [InlineData("GapTree", 6, 256, 64, 0, 0)]
    public void SmartPreservesEverySourceLine(string source, int pages, int lines, int labeled,
        int maxFalseMerges, int maxFalseSplits)
    {
        var samples = OcrLayoutReplay.Load(source);
        Assert.Equal(pages, samples.Count);
        Assert.Equal(lines, samples.Values.Sum(page => page.Length));
        Assert.Equal(labeled, samples.Values.Sum(page => page.Count(line => line.Group >= 0)));

        var total = new List<Pair>();
        var duration = TimeSpan.Zero;
        foreach (var (id, page) in samples)
        {
            output.WriteLine($"{source}/{id}，{page.Length} 行");
            var blocks = OcrLayoutReplay.Analyze(page, out var elapsed);
            var labeledBlocks = blocks.Select(block => block.Where(line => line.Group >= 0).ToArray())
                .Where(block => block.Length > 0).ToArray();
            var pairs = GetPairs(labeledBlocks, id is "6" or "6_r").ToArray();
            var groups = labeledBlocks.Select(block => string.Join(",", block.Select(line =>
                line.Order.HasValue ? $"{line.Group}.{line.Order}" : line.Group.ToString())));
            output.WriteLine($"  标注行分块 [{string.Join("] [", groups)}]");
            Report(pairs, elapsed);
            total.AddRange(pairs);
            duration += elapsed;
        }

        output.WriteLine($"{source} 共 {pages} 张，原文保留 {lines}/{lines}，标注 {labeled} 行");
        var (merged, split) = Report(total, duration);
        Assert.InRange(merged, 0, maxFalseMerges);
        Assert.InRange(split, 0, maxFalseSplits);
        Assert.DoesNotContain(total, pair => pair.Inverted == true);
    }

    private sealed record Pair(bool? ExpectedTogether, bool Together, bool? Inverted);

    private static IEnumerable<Pair> GetPairs(OcrLayoutReplay.Line[][] blocks, bool separateTitleAllowed)
    {
        var lines = blocks.SelectMany((block, index) => block.Select(line => (line, index))).ToArray();
        for (var i = 0; i < lines.Length; i++)
        {
            var (first, firstBlock) = lines[i];
            for (var j = i + 1; j < lines.Length; j++)
            {
                var (second, secondBlock) = lines[j];
                var sameGroup = first.Group == second.Group;
                // 竖排诗标题可独立成块，但仍应先于正文。HierText 没有顺序标注。
                var optional = separateTitleAllowed && sameGroup && (first.Order == 0 || second.Order == 0);
                bool? inverted = sameGroup && first.Order.HasValue ? first.Order > second.Order : null;
                yield return new Pair(optional ? null : sameGroup, firstBlock == secondBlock, inverted);
            }
        }
    }

    private (int Merged, int Split) Report(IReadOnlyList<Pair> pairs, TimeSpan elapsed)
    {
        var correct = pairs.Count(pair => pair.ExpectedTogether == true && pair.Together);
        var merged = pairs.Count(pair => pair.ExpectedTogether == false && pair.Together);
        var split = pairs.Count(pair => pair.ExpectedTogether == true && !pair.Together);
        var ordered = pairs.Count(pair => pair.Inverted.HasValue);
        var order = ordered == 0 ? "无顺序标注" :
            $"组内逆序 {pairs.Count(pair => pair.Inverted == true)}/{ordered}，" +
            $"其中块内逆序 {pairs.Count(pair => pair.Together && pair.Inverted == true)}/{pairs.Count(pair => pair.Together && pair.Inverted.HasValue)}";
        output.WriteLine($"  误合并 {merged}/{pairs.Count(pair => pair.ExpectedTogether == false)}，误拆分 {split}/{correct + split}，" +
            $"精确率 {Ratio(correct, correct + merged)}，召回率 {Ratio(correct, correct + split)}，" +
            $"同段行对 F1 {Ratio(2 * correct, 2 * correct + merged + split)}，{order}，耗时 {elapsed.TotalMilliseconds:F3} ms");
        return (merged, split);

        static string Ratio(int numerator, int denominator) =>
            denominator == 0 ? "无可比行对" : ((double)numerator / denominator).ToString("P2");
    }
}
