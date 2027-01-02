using STranslate.Plugin;
using System.Text;

namespace STranslate.Core;

internal static partial class OcrLayoutAnalyzer
{
    internal static void Apply(OcrResult ocrResult, LayoutAnalysisMode mode)
    {
        if ((ocrResult.OcrContents.Count == 0 && ocrResult.Regions.Count == 0) || !Utilities.HasBoxPoints(ocrResult))
            return;

        var contents = AnalyzeBlocks(ocrResult, mode).Select(x => x.ToOcrContent()).ToList();
        ocrResult.OcrContents.Clear();
        ocrResult.OcrContents.AddRange(contents);
    }

    internal static List<OcrContent> Analyze(IReadOnlyList<OcrContent> contents, LayoutAnalysisMode mode)
        => AnalyzeBlocks(contents, mode).Select(x => x.ToOcrContent()).ToList();

    internal static List<OcrLayoutBlock> AnalyzeBlocks(OcrResult ocrResult, LayoutAnalysisMode mode)
    {
        if (ocrResult.Regions.Count == 0)
            return AnalyzeBlocks(ocrResult.OcrContents, mode);

        var flat = ocrResult.OcrContents
            .Where(content => content is not Utilities.ProjectedOcrParagraph && !string.IsNullOrWhiteSpace(content.Text))
            .ToList();
        if (mode is LayoutAnalysisMode.Auto or LayoutAnalysisMode.Provider)
        {
            var paragraphs = CreateProviderBlocks(ocrResult);
            if (paragraphs.Count > 0)
                return mode == LayoutAnalysisMode.Provider ? paragraphs : AnalyzeAuto(flat, paragraphs, ocrResult.Regions);
        }

        if (flat.Count == 0)
            flat.AddRange(ocrResult.Regions.SelectMany(region => region.Paragraphs).SelectMany(paragraph => paragraph.Lines));
        return mode == LayoutAnalysisMode.Smart
            ? AnalyzeSmartSegments(flat, regions: ocrResult.Regions)
            : AnalyzeBlocks(flat, mode);
    }

    internal static List<OcrLayoutBlock> AnalyzeBlocks(IReadOnlyList<OcrContent> contents, LayoutAnalysisMode mode)
    {
        if (mode is LayoutAnalysisMode.NoMerge or LayoutAnalysisMode.Provider)
            return CreateNoMergeBlocks(contents);

        return AnalyzeSmartSegments(contents);
    }

    private static List<OcrLayoutBlock> AnalyzeSmartSegments(
        IReadOnlyList<OcrContent> contents, IReadOnlyDictionary<OcrContent, OcrLayoutBlock>? covered = null,
        IReadOnlyDictionary<OcrContent, List<LayoutItem>>? splitLines = null, List<OcrRegion>? regions = null)
    {
        var blocks = new List<OcrLayoutBlock>();
        var emitted = new HashSet<OcrLayoutBlock>();
        var items = new List<LayoutItem>();
        splitLines ??= PrepareSections(contents, regions);
        var breaks = GetStructuredBreaks(regions);

        for (var index = 0; index < contents.Count; index++)
        {
            var content = contents[index];
            if (string.IsNullOrWhiteSpace(content.Text))
                continue;

            // 固定段落和无框行都保留原位置，局部分析不可越过它们吞并前后两组文字。
            if (covered != null && covered.TryGetValue(content, out var paragraph))
            {
                FlushItems();
                if (emitted.Add(paragraph))
                    blocks.Add(paragraph);
                continue;
            }

            var item = LayoutItem.TryCreate(content, index);
            if (item == null)
            {
                FlushItems();
                blocks.Add(CreateNoMergeBlock(content));
                continue;
            }

            var parts = splitLines.GetValueOrDefault(content) ?? SplitEmbeddedNumberedList(item) ?? [item];
            if (parts.Count > 0 && breaks.TryGetValue((item.Bounds, item.Text), out var hint) &&
                (parts[^1].BreakAfter == OcrBreakType.None || hint == OcrBreakType.LineBreak))
                parts[^1].BreakAfter = hint;
            items.AddRange(parts);
        }

        FlushItems();
        return blocks;

        void FlushItems()
        {
            if (items.Count == 0)
                return;
            foreach (var segments in PrepareLines(items))
            {
                foreach (var region in GapTree.Regions(segments, line => line.Bounds.ToRect()))
                    blocks.AddRange(AnalyzeRegion(region));
            }
            items.Clear();
        }
    }

    // 结构行与扁平结果可能是不同实例。仅在原图范围和文字都吻合时借用行尾断点。
    private static Dictionary<(Bounds, string), OcrBreakType> GetStructuredBreaks(List<OcrRegion>? regions)
    {
        var hints = new Dictionary<(Bounds, string), OcrBreakType>();
        if (regions == null)
            return hints;

        foreach (var line in regions.SelectMany(region => region.Paragraphs).SelectMany(paragraph => paragraph.Lines))
        {
            var hint = GetBreakAfter(line);
            if (hint is not (OcrBreakType.LineBreak or OcrBreakType.LineWrap or OcrBreakType.Hyphen))
                continue;
            if (Bounds.TryFrom(line.BoxPoints) is { } box)
                hints[(box, line.Text.Trim())] = hint;
            if (LastWord(line) is { } word && Bounds.TryFrom(word.BoxPoints) is { } last)
                hints[(last, word.Text.Trim())] = hint;
        }
        return hints;
    }

    private static OcrContent? LastWord(OcrContent line) =>
        line.Words.Count > 0 && !string.IsNullOrWhiteSpace(line.Words[^1].Text) &&
        line.Text.TrimEnd().EndsWith(line.Words[^1].Text.Trim(), StringComparison.Ordinal) ? line.Words[^1] : null;

    private static OcrBreakType GetBreakAfter(OcrContent line) =>
        line.BreakAfter == OcrBreakType.None ? LastWord(line)?.BreakAfter ?? OcrBreakType.None : line.BreakAfter;

    private static List<OcrLayoutBlock> AnalyzeAuto(
        List<OcrContent> flat, List<OcrLayoutBlock> paragraphs, List<OcrRegion> regions)
    {
        // 扁平行和段落行可能是不同实例。用原图范围定位，再核对文本。
        var byLocation = new Dictionary<(Bounds Box, string Text), OcrContent>();
        flat.RemoveAll(content => Bounds.TryFrom(content.BoxPoints) is { } box &&
                                  !byLocation.TryAdd((box, content.Text.Trim()), content));
        var byText = flat.ToLookup(line => line.Text.Trim());
        var covered = new Dictionary<OcrContent, OcrLayoutBlock>();
        var boxOwners = new Dictionary<Bounds, OcrLayoutBlock>();
        var rejected = new HashSet<OcrLayoutBlock>();
        var splitLines = PrepareSections(paragraphs.SelectMany(block => block.SourceContents).Concat(flat).Distinct(), regions);
        var hasFlat = flat.Count > 0;

        foreach (var paragraph in paragraphs)
        {
            var hasOnlyParagraphBox = paragraph.LineBoxPoints.Count == 0 && paragraph.BoxPoints.Count > 0;
            Bounds? previous = null;
            int? previousNumber = null;
            foreach (var line in paragraph.SourceContents)
            {
                var bounds = Bounds.TryFrom(line.BoxPoints);
                if (line != paragraph.SourceContents[^1] && GetBreakAfter(line) == OcrBreakType.LineBreak ||
                    bounds == null && !hasOnlyParagraphBox ||
                    previous is { } last && bounds is { } current && HasLayoutConflict(last, current))
                    rejected.Add(paragraph);
                previous = bounds;

                if (TryGetOrderedListNumber(line.Text, out var number))
                {
                    if (number == previousNumber + 1)
                        rejected.Add(paragraph);
                    previousNumber = number;
                }

                var sections = splitLines.GetValueOrDefault(line);
                if (sections != null)
                    rejected.Add(paragraph);

                // 结构行可能覆盖扁平结果中的多个词。只有找到对应词时才按词核对覆盖。
                if (line.Words.Count > 0 && !HasMatch(line) && line.Words.Any(HasMatch))
                {
                    foreach (var word in line.Words)
                    {
                        var source = Match(word, Bounds.TryFrom(word.BoxPoints), paragraph);
                        // 用行原文切出的片段只输出一次，避免重新拼接扁平词时丢失标点间距。
                        if (sections != null && splitLines.TryAdd(source, sections))
                            sections = [];
                    }
                }
                else
                {
                    var source = Match(line, bounds, paragraph);
                    if (sections != null)
                        splitLines[source] = sections;
                }
            }
        }

        if (rejected.Count == 0 && covered.Count == flat.Count)
            return paragraphs;

        // 缺框原文只能依靠扁平顺序定位，不能先合并其两侧的行再把它追加到段落之后。
        var beforeGap = new Dictionary<OcrLayoutBlock, int>();
        var gap = 0;
        foreach (var content in flat)
        {
            if (covered.TryGetValue(content, out var paragraph) && !rejected.Contains(paragraph))
            {
                if (!beforeGap.TryAdd(paragraph, gap) && beforeGap[paragraph] != gap)
                    rejected.Add(paragraph);
            }
            else if (Bounds.TryFrom(content.BoxPoints) == null)
                gap++;
        }

        // 共享同一源行的段落均失去独占性，交由本地分析一次，保留其他段落。
        foreach (var content in flat)
        {
            if (covered.TryGetValue(content, out var paragraph) && rejected.Contains(paragraph))
                covered.Remove(content);
        }
        return AnalyzeSmartSegments(flat, covered, splitLines, regions);

        bool HasMatch(OcrContent content) => Bounds.TryFrom(content.BoxPoints) is { } box &&
                                             byLocation.ContainsKey((box, content.Text.Trim()));

        OcrContent Match(OcrContent line, Bounds? bounds, OcrLayoutBlock paragraph)
        {
            OcrContent? source = null;
            if (bounds is { } box)
            {
                byLocation.TryGetValue((box, line.Text.Trim()), out source);
                if (!boxOwners.TryAdd(box, paragraph))
                {
                    rejected.Add(boxOwners[box]);
                    rejected.Add(paragraph);
                }
            }

            // 一侧缺框时按相同文本逐次对应，保留其它位置的同名行。
            source ??= byText[line.Text.Trim()].FirstOrDefault(candidate =>
                !covered.ContainsKey(candidate) && (bounds == null || Bounds.TryFrom(candidate.BoxPoints) == null));
            if (source == null && covered.ContainsKey(line))
                source = line;
            if (source == null)
            {
                // 插件也可能只在结构中给出某些行，按原图位置补入扁平结果的工作副本。
                var index = hasFlat && bounds is { } area
                    ? flat.FindIndex(item => Bounds.TryFrom(item.BoxPoints) is { } other &&
                                             (other.Top > area.Top || other.Top == area.Top && other.Left > area.Left))
                    : -1;
                flat.Insert(index < 0 ? flat.Count : index, line);
                source = line;
            }

            if (bounds is { } location)
                byLocation.TryAdd((location, line.Text.Trim()), source);
            var last = paragraph.SourceContents[^1];
            if (splitLines.ContainsKey(source) || GetBreakAfter(source) == OcrBreakType.LineBreak &&
                line != last && line != LastWord(last))
                rejected.Add(paragraph);
            if (!covered.TryAdd(source, paragraph))
            {
                rejected.Add(covered[source]);
                rejected.Add(paragraph);
            }
            return source;
        }
    }

    private static bool HasLayoutConflict(Bounds previous, Bounds current)
    {
        var height = Math.Max(previous.Height, current.Height);
        var horizontalGap = Math.Max(current.Left - previous.Right, previous.Left - current.Right);
        return horizontalGap > height * 2 || VerticalGap(previous, current) > height * 1.25 ||
               current.Bottom < previous.Top;
    }

    private static List<OcrLayoutBlock> CreateProviderBlocks(OcrResult ocrResult)
    {
        var blocks = new List<OcrLayoutBlock>();

        foreach (var region in ocrResult.Regions)
        {
            foreach (var paragraph in region.Paragraphs)
            {
                var lines = paragraph.Lines
                    .Where(line => !string.IsNullOrWhiteSpace(line.Text))
                    .ToList();
                if (lines.Count == 0)
                    continue;

                var text = JoinTextWithSpacing(lines.Select(line => (line.Text, GetBreakAfter(line))));
                var lineBoxPoints = lines
                    .Where(line => Bounds.TryFrom(line.BoxPoints) != null)
                    .Select(line => CloneBoxPoints(line.BoxPoints))
                    .ToList();
                var boxPoints = Bounds.TryFrom(paragraph.BoxPoints) != null
                    ? CloneBoxPoints(paragraph.BoxPoints)
                    : CreateUnionBoxPoints(lineBoxPoints);

                blocks.Add(new OcrLayoutBlock
                {
                    Text = text,
                    BoxPoints = boxPoints,
                    LineBoxPoints = lineBoxPoints,
                    SourceContents = lines.ToArray(),
                    Source = OcrLayoutSource.Provider,
                    Confidence = 1
                });
            }
        }

        return blocks;
    }

    private static List<OcrLayoutBlock> CreateNoMergeBlocks(IReadOnlyList<OcrContent> contents) =>
        contents
            .Where(content => !string.IsNullOrWhiteSpace(content.Text))
            .Select(CreateNoMergeBlock)
            .ToList();

    private static OcrLayoutBlock CreateNoMergeBlock(OcrContent content)
    {
        var hasBox = Bounds.TryFrom(content.BoxPoints) != null;
        return new OcrLayoutBlock
        {
            Text = content.Text,
            BoxPoints = hasBox ? CloneBoxPoints(content.BoxPoints) : [],
            LineBoxPoints = hasBox ? [CloneBoxPoints(content.BoxPoints)] : [],
            SourceContents = [content],
            Source = OcrLayoutSource.NoMerge
        };
    }

    private static List<BoxPoint> CreateBoxPoints(Bounds bounds, System.Windows.Vector? axis = null)
    {
        var direction = axis ?? new System.Windows.Vector(1, 0);
        BoxPoint Point(double x, double y) =>
            new((float)(x * direction.X - y * direction.Y), (float)(y * direction.X + x * direction.Y));
        return
        [
            Point(bounds.Left, bounds.Top), Point(bounds.Right, bounds.Top),
            Point(bounds.Right, bounds.Bottom), Point(bounds.Left, bounds.Bottom)
        ];
    }

    private static List<BoxPoint> CreateUnionBoxPoints(IReadOnlyList<List<BoxPoint>> boxPointGroups)
    {
        var bounds = boxPointGroups
            .Where(points => points.Count > 0)
            .Select(Bounds.From)
            .ToList();

        return bounds.Count == 0
            ? []
            : CreateBoxPoints(Bounds.Union(bounds));
    }

    private static List<BoxPoint> CloneBoxPoints(IReadOnlyList<BoxPoint> boxPoints) =>
        boxPoints.Select(point => new BoxPoint(point.X, point.Y)).ToList();

    private static string JoinLineText(IReadOnlyList<LayoutItem> items) =>
        items.Count == 1 ? items[0].Text :
            JoinTextWithSpacing(items.Select(item => (item.Text, item.BreakAfter)), acrossLines: false);

    private static string JoinTextWithSpacing(
        IEnumerable<(string Text, OcrBreakType BreakAfter)> parts, bool acrossLines = true)
    {
        var text = new StringBuilder();
        var previous = string.Empty;
        var after = OcrBreakType.None;
        foreach (var (part, hint) in parts)
        {
            // 有的插件只标注断词，不在词框里补连字符。两种表示都不能在词中插入空格。
            if (acrossLines && (after == OcrBreakType.Hyphen ||
                after != OcrBreakType.LineBreak && ShouldMergeHyphenated(previous, part)))
            {
                if (previous[^1] is '-' or '\u00ad' or '\u2010')
                    text.Length--;
            }
            else if (NeedsSpace(previous, part, acrossLines))
                text.Append(' ');
            text.Append(part);
            previous = part;
            after = hint;
        }
        return text.ToString();
    }

    internal static bool NeedsSpace(string previous, string current, bool acrossLines = false)
    {
        if (string.IsNullOrWhiteSpace(previous) || string.IsNullOrWhiteSpace(current))
            return false;

        var left = previous[^1];
        var right = current[0];
        if (char.IsWhiteSpace(left) || char.IsWhiteSpace(right))
            return false;

        if (TextHelper.IsCjk(left) || TextHelper.IsCjk(right))
            return false;

        if (left is ',' or ';' or ':' or '!' or '?' or ')' && IsLatinLetter(right))
            return true;

        if (left == '.' && IsLatinLetter(right) && (acrossLines || TryGetOrderedListNumber(previous, out _)))
            return true;

        if (char.IsPunctuation(left) || char.IsPunctuation(right))
            return false;

        return true;
    }

    private static bool ShouldMergeHyphenated(string previous, string current)
    {
        if (previous.Length < 2 || string.IsNullOrWhiteSpace(current))
            return false;

        var beforeHyphen = previous[^2];
        var first = current[0];
        return previous[^1] is '-' or '\u00ad' or '\u2010' &&
               IsLatinLetter(beforeHyphen) &&
               IsLatinLetter(first) &&
               char.IsLower(first);
    }

    private static int CountWords(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static bool IsListStart(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (trimmed[0] is '-' or '*' or '+' or '•' or '·' or '●' or '▪')
            return trimmed.Length == 1 || char.IsWhiteSpace(trimmed[1]);

        return TryGetOrderedListNumber(trimmed, out _);
    }

    private static bool TryGetOrderedListNumber(string text, out int number)
    {
        number = 0;
        var trimmed = text.TrimStart();
        var digitCount = 0;
        while (digitCount < trimmed.Length && char.IsDigit(trimmed[digitCount]))
            digitCount++;

        return digitCount > 0 && digitCount < trimmed.Length &&
               trimmed[digitCount] is '.' or ')' or '）' or '、' &&
               (digitCount + 1 == trimmed.Length || char.IsWhiteSpace(trimmed[digitCount + 1]) ||
                TextHelper.IsCjk(trimmed[digitCount + 1])) &&
               int.TryParse(trimmed.AsSpan(0, digitCount), out number);
    }

    private static bool HasSentenceEnding(string text) =>
        text.IndexOfAny(['.', '!', '?', ';', ':', '。', '！', '？', '；', '：']) >= 0;

    private static bool EndsWithSentenceEnding(string text)
    {
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch) || ch is '"' or '\'' or ')' or ']' or '}' or '”' or '’')
                continue;

            return ch is '.' or '!' or '?' or ';' or ':' or '。' or '！' or '？' or '；' or '：';
        }

        return false;
    }

    private static bool StartsWithUpperLatin(string text)
    {
        foreach (var ch in text.TrimStart())
        {
            if (ch is '"' or '\'' or '(' or '[' or '{' or '“' or '‘')
                continue;

            return ch is >= 'A' and <= 'Z';
        }

        return false;
    }

    private static bool IsLatinLetter(char ch) =>
        (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z');

    private static double VerticalGap(Bounds top, Bounds bottom) =>
        Math.Max(0, bottom.Top - top.Bottom);

    private readonly record struct Bounds(double Left, double Top, double Right, double Bottom)
    {
        internal double Width => Right - Left;

        internal double Height => Bottom - Top;

        internal System.Windows.Rect ToRect() => new(Left, Top, Width, Height);

        internal double CenterY => (Top + Bottom) / 2;

        internal double CenterX => (Left + Right) / 2;

        internal static Bounds? TryFrom(IReadOnlyList<BoxPoint>? points)
        {
            if (points is not { Count: > 0 } || points.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y)))
                return null;

            var bounds = From(points);
            return bounds.Width > 0 && bounds.Height > 0 ? bounds : null;
        }

        internal static Bounds From(IReadOnlyList<BoxPoint> points) =>
            new(
                points.Min(p => p.X),
                points.Min(p => p.Y),
                points.Max(p => p.X),
                points.Max(p => p.Y));

        internal static Bounds Union(IEnumerable<Bounds> bounds)
        {
            var list = bounds.ToList();
            return new Bounds(
                list.Min(x => x.Left),
                list.Min(x => x.Top),
                list.Max(x => x.Right),
                list.Max(x => x.Bottom));
        }
    }
}
