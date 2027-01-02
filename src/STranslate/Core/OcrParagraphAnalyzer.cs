using STranslate.Plugin;

namespace STranslate.Core;

internal static partial class OcrLayoutAnalyzer
{
    // joins[i] 是第 i 行与上一行相连的置信度，0 表示段首。只改相邻边界，不移动或复制行段。
    private static IEnumerable<OcrLayoutBlock> AnalyzeRegion(List<LineSegment> lines)
    {
        if (lines.Count == 1)
        {
            yield return CreateParagraphBlock(lines, 1);
            yield break;
        }

        var metrics = RegionMetrics.From(lines);
        var joins = new double[lines.Count + 1];
        for (var i = 1; i < lines.Count; i++)
            joins[i] = JoinConfidence(lines[i - 1], lines[i], metrics);

        RestoreIsolatedLines(lines, joins);
        for (var start = 0; start < lines.Count;)
        {
            var end = start + 1;
            while (joins[end] > 0)
                end++;
            CheckParagraph(lines[start..end], joins.AsSpan(start, end - start), metrics);
            start = end;
        }

        // 相邻切口围出的半开区间首尾相接，恰好覆盖 GapTree 交给本区的每个行段一次。
        var first = 0;
        var confidence = 1d;
        for (var i = 1; i <= lines.Count; i++)
        {
            if (joins[i] > 0)
            {
                confidence = Math.Min(confidence, joins[i]);
                continue;
            }
            yield return CreateParagraphBlock(lines[first..i], confidence);
            first = i;
            confidence = 1;
        }
    }

    private static bool IsBoundary(LineSegment previous, LineSegment current) =>
        previous.BreakAfter == OcrBreakType.LineBreak || previous.IsMenuLabel || current.IsMenuLabel ||
        previous.IsTableCell || current.IsTableCell || current.IsListItem;

    private static bool IsContinuation(LineSegment previous, LineSegment current) =>
        previous.BreakAfter is OcrBreakType.LineWrap or OcrBreakType.Hyphen ||
        ShouldMergeHyphenated(previous.Text, current.Text);

    private static double JoinConfidence(LineSegment previous, LineSegment current, RegionMetrics metrics)
    {
        if (IsBoundary(previous, current))
            return 0;

        var a = previous.Bounds;
        var b = current.Bounds;
        var height = metrics.Height;
        var minHeight = Math.Min(a.Height, b.Height);
        var maxHeight = Math.Max(a.Height, b.Height);
        var gap = b.Top - a.Bottom;
        var left = Math.Abs(a.Left - b.Left);
        var overlap = (Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left)) / Math.Min(a.Width, b.Width);
        if (minHeight <= 0 || gap < -minHeight * 0.55 || gap > height * 1.25 ||
            overlap < 0.45 && left > height * 1.2 || overlap < 0.7 && left > height * 2.5)
            return 0;

        // 窄栏正文常夹有独立短词。紧排时仍排除同行的单元格和连续的菜单项。
        var tight = gap <= height * 0.25 &&
            Math.Min(left, Math.Abs(a.CenterX - b.CenterX)) <= height * 0.35 &&
            (metrics.Dense || !previous.HasRowPeers && !current.HasRowPeers && !IsLabelPair(previous, current));
        if (maxHeight > minHeight * (tight ? 1.6 : 1.45))
            return 0;

        if (IsContinuation(previous, current) || previous.IsListItem && b.Left > a.Left + height * 0.8)
            return 0.95;
        if (previous.IsCompactLabel && current.IsCompactLabel)
            return 0;

        if (!previous.IsListItem && gap > metrics.ParagraphGap &&
            (EndsWithSentenceEnding(previous.Text) || StartsWithUpperLatin(current.Text)))
            return 0;

        if (!tight && (IsShortLabel(previous) || IsShortLabel(current)))
        {
            var shortTail = gap <= height * 0.55 && left <= height * 0.8 && b.Width <= a.Width * 0.75 &&
                !EndsWithSentenceEnding(previous.Text) && (char.IsLower(current.Text[0]) ||
                    TextHelper.IsCjk(current.Text[0]) || previous.Text[^1] is ',' or '，');
            if (!shortTail)
                return 0;
        }

        var horizontal = Math.Max(overlap, 1 - left / (height * 1.2));
        var vertical = 1 - Math.Max(0, gap) / (height * 1.25);
        var confidence = horizontal * 0.45 + vertical * 0.35 + minHeight / maxHeight * 0.20;
        return confidence >= 0.48 ? confidence : 0;
    }

    private static bool IsLabelPair(LineSegment a, LineSegment b) =>
        StartsWithUpperLatin(a.Text) && StartsWithUpperLatin(b.Text) &&
        a.Text.Any(char.IsLower) && b.Text.Any(char.IsLower);

    private static bool IsShortLabel(LineSegment line) =>
        !line.IsVerticalCjk && !line.IsListItem && line.Text.Length <= 14 &&
        line.Bounds.Width <= line.Bounds.Height * 6.2 && !line.Text.Any(char.IsWhiteSpace) &&
        !HasSentenceEnding(line.Text);

    private static void RestoreIsolatedLines(List<LineSegment> lines, double[] joins)
    {
        // 在初分结果上一次性收集建议。若孤行上下都可接，保留独立，避免按遍历方向连锁吞并。
        var candidates = new bool[joins.Length];
        for (var i = 1; i < lines.Count; i++)
        {
            if (joins[i] > 0 || joins[i - 1] > 0 && joins[i + 1] > 0)
                continue;
            var previous = lines[i - 1];
            var current = lines[i];
            if (IsBoundary(previous, current) || previous.IsListItem || previous.HasRowPeers || current.HasRowPeers ||
                previous.IsCompactLabel && current.IsCompactLabel || EndsWithSentenceEnding(previous.Text) ||
                IsLabelPair(previous, current) && IsShortLabel(previous) && IsShortLabel(current))
                continue;

            var a = previous.Bounds;
            var b = current.Bounds;
            var height = Math.Min(a.Height, b.Height);
            var gap = b.Top - a.Bottom;
            if (height <= 0 || gap < -height * 0.15 || gap > height * 0.55 || Math.Abs(a.Left - b.Left) > height * 0.75 ||
                a.Height > b.Height * 1.45 && (StartsWithUpperLatin(current.Text) || TextHelper.IsCjk(current.Text[0])))
                continue;

            // 末行可以较短，首行可以略缩进，但右缘应接近下段正文。
            var tail = joins[i + 1] == 0 && b.Right <= a.Right + a.Height * 1.2;
            var head = joins[i - 1] == 0 && Math.Abs(a.Right - b.Right) <= b.Height * 1.2;
            candidates[i] = tail || head;
        }

        for (var i = 1; i < lines.Count; i++)
        {
            if (candidates[i] && !candidates[i - 1] && !candidates[i + 1])
                joins[i] = 0.6;
        }
    }

    private static void CheckParagraph(List<LineSegment> lines, Span<double> joins, RegionMetrics metrics)
    {
        if (lines.Count < 2)
            return;

        // 首行可缩进，末行可不足一行。只在初分完成后统计一次正文宽度和左缘。
        var height = metrics.Height;
        var bodyLeft = lines.Count == 2 ? lines[0].Bounds.Left : Median(lines.Skip(1).Select(line => line.Bounds.Left));
        var bodyWidth = Median(lines.Select(line => line.Bounds.Width));
        var bodyHeight = lines.Count >= 3 ? Median(lines.Select(line => line.Bounds.Height)) : height;
        for (var i = 0; i < lines.Count; i++)
        {
            var current = lines[i];
            var b = current.Bounds;
            // 多行正文中混入明显更高、更短的标题时，两侧都要检查，不能只检查标题之前。
            if (lines.Count >= 3 && b.Height > bodyHeight * 1.3 && b.Width < bodyWidth * 0.75)
            {
                if (i > 0 && !IsContinuation(lines[i - 1], current))
                    joins[i] = 0;
                if (i + 1 < lines.Count && !IsContinuation(current, lines[i + 1]))
                    joins[i + 1] = 0;
            }
            if (i == 0 || lines[i - 1].IsListItem || IsContinuation(lines[i - 1], current))
                continue;

            var a = lines[i - 1].Bounds;
            var shortLine = a.Width <= b.Width * 0.82 ||
                a.Width <= bodyWidth * 0.72 && bodyWidth - a.Width >= height * 2.2;
            if (!shortLine)
                continue;
            var indent = b.Left - bodyLeft;
            if (a.Left <= bodyLeft + height * 0.45 && indent >= height * 0.55 && indent <= height * 2.5 ||
                b.Top - a.Bottom > metrics.ParagraphGap && b.Left <= a.Left + height * 0.4)
                joins[i] = 0;
        }
    }

    private readonly record struct RegionMetrics(double Height, double ParagraphGap, bool Dense)
    {
        internal static RegionMetrics From(List<LineSegment> lines)
        {
            var height = Median(lines.Select(line => line.Bounds.Height));
            var gaps = new List<double>();
            for (var i = 1; i < lines.Count; i++)
            {
                var gap = lines[i].Bounds.Top - lines[i - 1].Bounds.Bottom;
                if (gap >= -height * 0.25 && gap <= height * 0.65)
                    gaps.Add(gap);
            }
            var normal = gaps.Count == 0 ? height : Median(gaps);
            var threshold = Math.Clamp(normal + height * 0.45, height * 0.72, height * 0.8);
            var dense = lines.Count >= 3 && normal <= height * 0.15 && !lines.Any(line => line.HasRowPeers) &&
                lines.Any(line => line.Text.Any(char.IsWhiteSpace));
            if (dense)
            {
                var left = Median(lines.Select(line => line.Bounds.Left));
                var width = Median(lines.Select(line => line.Bounds.Width));
                var aligned = lines.Count(line => Math.Abs(line.Bounds.Left - left) <= height * 0.35 &&
                                                 Math.Abs(line.Bounds.Width - width) <= width * 0.3);
                dense = aligned >= 3 && aligned >= lines.Count * 0.6;
            }
            return new(height, threshold, dense);
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2 : ordered[middle];
    }

    private static OcrLayoutBlock CreateParagraphBlock(List<LineSegment> lines, double confidence)
    {
        // 排版计算可能经过旋转，标注、覆盖和原文选择只用原图坐标。
        var lineBoxes = lines.Select(line => line.Items.Count == 1
            ? CloneBoxPoints(line.Items[0].Content.BoxPoints)
            : CreateUnionBoxPoints(line.Items.Select(item => item.Content.BoxPoints).ToList())).ToList();
        return new OcrLayoutBlock
        {
            Text = JoinTextWithSpacing(lines.Select(line => (line.Text, line.BreakAfter))),
            BoxPoints = lineBoxes.Count == 1 && lineBoxes[0].Count >= 3
                ? CloneBoxPoints(lineBoxes[0]) : CreateUnionBoxPoints(lineBoxes),
            LineBoxPoints = lineBoxes,
            SourceContents = lines.SelectMany(line => line.Items.Select(item => item.Content)).ToArray(),
            SourceLineIndices = lines.SelectMany((line, index) => Enumerable.Repeat(index, line.Items.Count)).ToArray(),
            Source = OcrLayoutSource.Smart,
            Confidence = confidence
        };
    }
}
