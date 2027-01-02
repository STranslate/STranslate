using STranslate.Plugin;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;

namespace STranslate.Core;

internal static class OcrWordBuilder
{
    internal static ObservableCollection<OcrWord> CreateFromLayoutBlocks(IReadOnlyList<OcrLayoutBlock> blocks) =>
        CreateIndexedCollectionFromGroups(blocks.Select(CreateFromLayoutBlock), separateParagraphs: true);

    internal static IEnumerable<OcrWord> CreateFromLayoutBlock(OcrLayoutBlock block)
    {
        var contents = block.SourceContents;
        if (contents.Count == 0 ||
            block.Source == OcrLayoutSource.Provider && block.LineBoxPoints.Count == 0 && block.BoxPoints.Count > 0)
            contents = [block.ToOcrContent()];

        // 分段已确定阅读顺序；按原图 Y 再排序会打乱竖排、旋转文字及基线略有偏差的同排词。
        var previousLine = -1;
        for (var i = 0; i < contents.Count; i++)
        {
            var content = contents[i];
            var line = block.SourceLineIndices.Count == 0 ? i : block.SourceLineIndices[i];
            if (i > 0 && line != previousLine)
                yield return CreateTextOnlyWord(Environment.NewLine);
            else if (i > 0 && OcrLayoutAnalyzer.NeedsSpace(contents[i - 1].Text, content.Text))
                yield return CreateTextOnlyWord(" ");
            previousLine = line;

            if (content.BoxPoints is not { Count: > 0 } || !IsSelectableBounds(BoxPointLayout.BoundingRect(content.BoxPoints)))
            {
                yield return CreateTextOnlyWord(content.Text);
                continue;
            }

            var box = OcrReadingBox.From(content);
            for (var j = 0; j < content.Text.Length; j++)
            {
                yield return new OcrWord
                {
                    Text = content.Text[j].ToString(),
                    BoundingBox = box.CharacterBounds(j, content.Text.Length),
                    VisualLineIndex = line
                };
            }
        }
    }

    internal static IEnumerable<OcrWord> WordsOrText(IReadOnlyList<OcrWord> words, string text) =>
        words.Count > 0 ? words : [CreateTextOnlyWord(text)];

    public static ObservableCollection<OcrWord> CreateFromOcrContents(IEnumerable<OcrContent>? contents)
    {
        if (contents == null)
            return [];

        var blocks = contents
            .Where(content => !string.IsNullOrEmpty(content.Text) &&
                              content.BoxPoints != null &&
                              content.BoxPoints.Count > 0)
            .Select(content => new OcrTextBlock(content.Text, CalculateBoundingBox(content.BoxPoints!)))
            .Where(block => IsSelectableBounds(block.BoundingBox))
            .OrderBy(block => block.BoundingBox.Top)
            .ThenBy(block => block.BoundingBox.Left)
            .ToList();

        var words = new List<OcrWord>();
        OcrTextBlock? previousBlock = null;
        foreach (var block in blocks)
        {
            if (previousBlock != null)
            {
                var separator = GetSeparator(previousBlock, block);
                if (!string.IsNullOrEmpty(separator))
                    words.Add(CreateTextOnlyWord(separator));
            }

            var avgCharWidth = block.BoundingBox.Width / Math.Max(block.Text.Length, 1);
            for (var i = 0; i < block.Text.Length; i++)
            {
                words.Add(new OcrWord
                {
                    Text = block.Text[i].ToString(),
                    BoundingBox = new Rect(
                        block.BoundingBox.Left + avgCharWidth * i,
                        block.BoundingBox.Top,
                        avgCharWidth,
                        block.BoundingBox.Height)
                });
            }

            previousBlock = block;
        }

        return CreateIndexedCollection(words, preserveOrder: true);
    }

    /// <summary>按绘制时的断行规则取得行框，省略或裁剪的文字仍占用全文索引。</summary>
    internal static IReadOnlyList<OcrWord> CreateTranslatedLines(ImageTranslateOverlayItem item)
    {
        var words = new List<OcrWord>();
        var text = item.Text;
        var formatted = item.FormattedText;
        var source = new OverlayTextSource(text, item.Plan.FontSize);
        var paragraph = new OverlayParagraph(source.Properties, formatted);
        using var formatter = TextFormatter.Create(TextFormattingMode.Ideal);
        var start = 0;
        var height = 0d;
        while (start < text.Length && height < formatted.Height)
        {
            using var line = formatter.FormatLine(source, start, formatted.MaxTextWidth, paragraph, null);
            if (line.Length == 0)
                break;

            var end = Math.Min(start + line.Length, text.Length);
            // 换行符只参与复制全文，双击选行不应把它们带入选区。
            var visibleEnd = Math.Min(start + line.Length - line.NewlineLength, text.Length);
            height += line.Height;
            var lastLine = height >= formatted.Height - 0.001;
            // 最后一行可能因省略号而提前结束。按原始 FormattedText 的实际命中范围
            // 确定分界，避免把隐藏尾部算进双击选行或将省略号本身算作字符。
            if (formatted.Trimming != TextTrimming.None && (line.HasOverflowed || lastLine && end < text.Length))
            {
                if (lastLine)
                    end = text.Length;
                visibleEnd = FindVisibleEnd(item, start, end);
            }
            AddLine(start, visibleEnd);
            if (visibleEnd < end)
                words.Add(CreateTextOnlyWord(text[visibleEnd..end]));
            start = end;
            if (lastLine)
                break;
        }
        if (start < text.Length)
            words.Add(CreateTextOnlyWord(text[start..]));
        return words;

        void AddLine(int from, int to)
        {
            if (from >= to)
                return;
            var bounds = formatted.BuildHighlightGeometry(item.TextPosition, from, to - from)?.Bounds ?? Rect.Empty;
            bounds.Intersect(item.Plan.TextClipRect);
            words.Add(IsSelectableBounds(bounds)
                ? new OcrTranslatedLine(item, from) { Text = text[from..to], BoundingBox = bounds }
                : CreateTextOnlyWord(text[from..to]));
        }
    }

    private static int FindVisibleEnd(ImageTranslateOverlayItem item, int start, int end)
    {
        // 组合字符和代理对的后半部分可能是零宽，按文本元素查找以免误判为省略起点。
        var elements = StringInfo.ParseCombiningCharacters(item.Text[start..end]);
        var low = 0;
        var high = elements.Length;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            var from = start + elements[mid];
            var to = mid + 1 < elements.Length ? start + elements[mid + 1] : end;
            var bounds = item.FormattedText.BuildHighlightGeometry(item.TextPosition, from, to - from)?.Bounds ?? Rect.Empty;
            if (IsSelectableBounds(Rect.Intersect(bounds, item.Plan.TextClipRect)))
                low = mid + 1;
            else
                high = mid;
        }
        return low == elements.Length ? end : start + elements[low];
    }

    public static IReadOnlyList<OcrWord> CreateFromFormattedText(
        string text,
        FormattedText formattedText,
        Point origin,
        Rect clipRect,
        double scaleFactor, bool preserveClippedText = false, int textOffset = 0)
    {
        if (string.IsNullOrEmpty(text) ||
            clipRect.IsEmpty ||
            clipRect.Width <= 0 ||
            clipRect.Height <= 0 ||
            scaleFactor <= 0)
        {
            return [];
        }

        var words = new List<OcrWord>();
        for (var i = 0; i < text.Length; i++)
        {
            var geometry = formattedText.BuildHighlightGeometry(origin, textOffset + i, 1);
            var bounds = geometry?.Bounds ?? Rect.Empty;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            {
                // 裁剪/省略只影响命中框，不能删掉复制全文或整段所需的逻辑字符。
                if (preserveClippedText || char.IsWhiteSpace(text[i]))
                    words.Add(CreateTextOnlyWord(text[i].ToString()));
                continue;
            }

            var clippedBounds = Rect.Intersect(bounds, clipRect);
            if (clippedBounds.IsEmpty || clippedBounds.Width <= 0 || clippedBounds.Height <= 0)
            {
                if (preserveClippedText)
                    words.Add(CreateTextOnlyWord(text[i].ToString()));
                continue;
            }

            words.Add(new OcrWord
            {
                Text = text[i].ToString(),
                BoundingBox = ScaleRect(clippedBounds, scaleFactor)
            });
        }

        return words;
    }

    public static ObservableCollection<OcrWord> CreateIndexedCollection(IEnumerable<OcrWord> words, bool preserveOrder = false)
    {
        var indexedWords = words
            .Where(word => !string.IsNullOrEmpty(word.Text) &&
                           (IsSelectableBounds(word.BoundingBox) || word.BoundingBox.IsEmpty))
            .ToList();

        if (!preserveOrder)
        {
            indexedWords = indexedWords
                .OrderBy(word => IsSelectableBounds(word.BoundingBox) ? word.BoundingBox.Top : double.MaxValue)
                .ThenBy(word => IsSelectableBounds(word.BoundingBox) ? word.BoundingBox.Left : double.MaxValue)
                .ToList();
        }

        var nextVisualLineIndex = 0;
        AssignVisualLineIndexes(indexedWords, ref nextVisualLineIndex);
        AssignTextIndexes(indexedWords);

        return new ObservableCollection<OcrWord>(indexedWords);
    }

    public static ObservableCollection<OcrWord> CreateIndexedCollectionFromGroups(
        IEnumerable<IEnumerable<OcrWord>> wordGroups, bool separateParagraphs = false)
    {
        var indexedWords = new List<OcrWord>();
        var nextVisualLineIndex = 0;
        var paragraphIndex = 0;
        foreach (var wordGroup in wordGroups)
        {
            // 段落编号与输入布局块一一对应，空组也应保留索引。
            var groupIndex = paragraphIndex++;
            var groupWords = wordGroup
                .Where(word => !string.IsNullOrEmpty(word.Text) &&
                               (IsSelectableBounds(word.BoundingBox) || word.BoundingBox.IsEmpty))
                .ToList();

            if (groupWords.Count == 0)
                continue;
            if (separateParagraphs && indexedWords.Count > 0)
                indexedWords.Add(CreateTextOnlyWord(Environment.NewLine));
            foreach (var word in groupWords)
                word.ParagraphIndex = groupIndex;
            AssignVisualLineIndexes(groupWords, ref nextVisualLineIndex);
            indexedWords.AddRange(groupWords);
        }

        AssignTextIndexes(indexedWords);
        return new ObservableCollection<OcrWord>(indexedWords);
    }

    private static Rect CalculateBoundingBox(IReadOnlyCollection<BoxPoint> boxPoints)
    {
        var minX = boxPoints.Min(point => point.X);
        var minY = boxPoints.Min(point => point.Y);
        var maxX = boxPoints.Max(point => point.X);
        var maxY = boxPoints.Max(point => point.Y);

        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    private static Rect ScaleRect(Rect rect, double scaleFactor) =>
        new(
            rect.Left * scaleFactor,
            rect.Top * scaleFactor,
            rect.Width * scaleFactor,
            rect.Height * scaleFactor);

    private static OcrWord CreateTextOnlyWord(string text) =>
        new()
        {
            Text = text,
            BoundingBox = Rect.Empty
        };

    private static string GetSeparator(OcrTextBlock previous, OcrTextBlock current)
    {
        if (IsNextLine(previous.BoundingBox, current.BoundingBox))
            return Environment.NewLine;

        if (NeedsSpaceBetween(previous.Text, current.Text) &&
            current.BoundingBox.Left > previous.BoundingBox.Right)
        {
            return " ";
        }

        return string.Empty;
    }

    private static bool IsNextLine(Rect previous, Rect current)
    {
        var previousCenterY = previous.Top + previous.Height / 2;
        var currentCenterY = current.Top + current.Height / 2;
        var sameLineTolerance = Math.Max(previous.Height, current.Height) * 0.6;
        return Math.Abs(currentCenterY - previousCenterY) > sameLineTolerance;
    }

    private static bool NeedsSpaceBetween(string previous, string current) =>
        previous.Length > 0 &&
        current.Length > 0 &&
        !char.IsWhiteSpace(previous[^1]) &&
        !char.IsWhiteSpace(current[0]);

    private static bool IsSelectableBounds(Rect rect) =>
        !rect.IsEmpty && rect.Width > 0 && rect.Height > 0 &&
        double.IsFinite(rect.Width) && double.IsFinite(rect.Height);

    private static void AssignVisualLineIndexes(
        IReadOnlyList<OcrWord> words,
        ref int nextVisualLineIndex)
    {
        OcrWord? previousSelectableWord = null;
        var currentVisualLineIndex = -1;
        var previousLine = -1;
        foreach (var word in words)
        {
            var sourceLine = word.VisualLineIndex;
            word.VisualLineIndex = -1;
            if (!IsSelectableBounds(word.BoundingBox))
                continue;

            if (previousSelectableWord == null ||
                (sourceLine >= 0 ? sourceLine != previousLine : IsNextLine(previousSelectableWord.BoundingBox, word.BoundingBox)))
            {
                currentVisualLineIndex = nextVisualLineIndex++;
            }

            word.VisualLineIndex = currentVisualLineIndex;
            previousSelectableWord = word;
            previousLine = sourceLine;
        }
    }

    private static void AssignTextIndexes(IReadOnlyList<OcrWord> words)
    {
        var currentIndex = 0;
        foreach (var word in words)
        {
            word.StartIndexInFullText = currentIndex;
            currentIndex += word.Text.Length;
        }
    }

    private sealed record OcrTextBlock(string Text, Rect BoundingBox);

    // FormattedText 不公开每行的文本范围。只为取断行位置提供同字体、同宽度的纯文本源，
    // 不在选择数据中保留 TextFormatter 或 TextLine。
    private sealed class OverlayTextSource(string text, double fontSize) : TextSource
    {
        internal TextRunProperties Properties { get; } = new OverlayRunProperties(fontSize);

        public override TextRun GetTextRun(int index) => index >= text.Length
            ? new TextEndOfParagraph(1)
            : new TextCharacters(text, index, text.Length - index, Properties);

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int limit) =>
            new(limit, new(Properties.CultureInfo, new CharacterBufferRange(text, 0, Math.Min(limit, text.Length))));

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int index) => index;
    }

    private sealed class OverlayRunProperties(double fontSize) : TextRunProperties
    {
        public override Typeface Typeface => ImageTranslateOverlayItem.TextTypeface;
        public override double FontRenderingEmSize => fontSize;
        public override double FontHintingEmSize => fontSize;
        public override CultureInfo CultureInfo => CultureInfo.CurrentCulture;
        public override Brush ForegroundBrush => Brushes.Black;
        public override Brush? BackgroundBrush => null;
        public override TextDecorationCollection? TextDecorations => null;
        public override TextEffectCollection? TextEffects => null;
    }

    private sealed class OverlayParagraph(TextRunProperties properties, FormattedText formatted) : TextParagraphProperties
    {
        public override TextRunProperties DefaultTextRunProperties => properties;
        public override FlowDirection FlowDirection => formatted.FlowDirection;
        public override TextAlignment TextAlignment => formatted.TextAlignment;
        public override double LineHeight => formatted.LineHeight;
        public override TextWrapping TextWrapping => formatted.Trimming == TextTrimming.None
            ? TextWrapping.Wrap : TextWrapping.WrapWithOverflow;
        public override bool FirstLineInParagraph => true;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
    }
}
