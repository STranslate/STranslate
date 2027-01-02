using STranslate.Plugin;
using System.Windows;

namespace STranslate.Core;

internal static partial class OcrLayoutAnalyzer
{
    private static IEnumerable<List<LineSegment>> PrepareLines(List<LayoutItem> items)
    {
        foreach (var (group, _) in NormalizeDirections(items))
        {
            var rows = BuildVisualRows(group);
            MarkColumnBoundaries(rows);
            var segments = new List<LineSegment>();
            foreach (var row in rows)
            {
                var parts = SplitRow(row);
                segments.AddRange(parts.Select(part => new LineSegment(part, parts.Count)));
            }
            yield return segments;
        }
    }

    private static IEnumerable<(List<LayoutItem> Items, Vector Axis)> NormalizeDirections(List<LayoutItem> items)
    {
        // 长边优先确定方向，允许短词的顶点有少量偏移。不同方向独立恢复视觉行。
        var groups = new List<List<LayoutItem>>();
        foreach (var item in items.OrderByDescending(item => item.Baseline.LengthSquared))
        {
            var group = groups.FirstOrDefault(group =>
                Math.Abs(Vector.AngleBetween(group[0].Baseline, item.Baseline)) <= 10);
            if (group == null)
                groups.Add([item]);
            else
                group.Add(item);
        }

        foreach (var group in groups.OrderBy(group => group.Min(item => item.Bounds.Top)))
        {
            var axis = new Vector(group.Sum(item => item.Baseline.X), group.Sum(item => item.Baseline.Y));
            if (axis.LengthSquared == 0 || axis.X > 0 && Math.Abs(axis.Y) <= axis.X * 0.005)
                axis = new Vector(1, 0);
            else
            {
                axis.Normalize();
                foreach (var item in group)
                    item.Project(axis);
            }
            yield return (group, axis);
        }
    }

    private static List<List<LayoutItem>> BuildVisualRows(List<LayoutItem> items)
    {
        var rows = new List<List<LayoutItem>>();
        foreach (var item in items.OrderBy(x => x.Bounds.CenterY).ThenBy(x => x.Bounds.Left))
        {
            // 首框是固定基线，旁栏高框不能逐步扩大匹配范围。只需回看最近一行高内的候选。
            List<LayoutItem>? best = null;
            var bestOverlap = 0d;
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                var anchor = rows[i][0].Bounds;
                if (item.Bounds.CenterY - anchor.CenterY > item.Bounds.Height)
                    break;
                var overlap = RowOverlap(anchor, item.Bounds);
                if (overlap > bestOverlap)
                {
                    best = rows[i];
                    bestOverlap = overlap;
                }
            }

            if (best == null)
                rows.Add([item]);
            else
                best.Add(item);
        }

        foreach (var row in rows)
            row.Sort((a, b) => a.Bounds.Left == b.Bounds.Left
                ? a.Index.CompareTo(b.Index) : a.Bounds.Left.CompareTo(b.Bounds.Left));
        return rows;
    }

    private static double RowOverlap(Bounds first, Bounds second)
    {
        var height = Math.Min(first.Height, second.Height);
        if (height <= 0 || Math.Max(first.Height, second.Height) > height * 1.8)
            return 0;
        var overlap = (Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top)) / height;
        return overlap >= 0.55 ? overlap : 0;
    }

    // 同一处留白同时供同行切分和后续段落判断使用。先保留所有碎片，等邻行证据齐全再合并。
    private static void MarkColumnBoundaries(List<List<LayoutItem>> rows)
    {
        var gaps = new List<ColumnGap>();
        foreach (var row in rows)
        {
            for (var i = 1; i < row.Count; i++)
            {
                var gap = new ColumnGap(row[i - 1], row[i]);
                var height = gap.Height;
                if (gap.Width < height * 0.35 || gap.Left.Bounds.Width <= height * 1.25)
                    continue;

                for (var j = gaps.Count - 1; j >= 0; j--)
                {
                    var previous = gaps[j];
                    var distance = gap.Right.Bounds.CenterY - previous.Right.Bounds.CenterY;
                    if (distance > height * 3)
                        break;
                    // 找到最近的同栏空白就停止，跳行匹配会把紧排正文误判成疏排表格。
                    if (distance >= height * 0.6 && gap.TryMatch(previous, distance))
                        break;
                }
                gaps.Add(gap);
            }
        }
    }

    private sealed class ColumnGap(LayoutItem left, LayoutItem right)
    {
        internal LayoutItem Left { get; } = left;
        internal LayoutItem Right { get; } = right;
        internal double Height { get; } = (left.Bounds.Height + right.Bounds.Height) / 2;
        internal double Width => Right.Bounds.Left - Left.Bounds.Right;
        private ColumnGap? PreviousRow { get; set; }

        // 窄栏须有较长的正文支撑。裁到两行的表格也可用较宽的重复空白确认分列。
        private bool IsWide => Math.Min(Left.Bounds.Width, Right.Bounds.Width) >= Height * 3 &&
            (Math.Max(Left.Bounds.Width, Right.Bounds.Width) >= Height * 6 || Width >= Height);

        internal bool TryMatch(ColumnGap previous, double distance)
        {
            var overlap = Math.Min(Right.Bounds.Left, previous.Right.Bounds.Left) -
                          Math.Max(Left.Bounds.Right, previous.Left.Bounds.Right);
            var offset = Math.Abs(Right.Bounds.Left - previous.Right.Bounds.Left);
            if (overlap < Height * 0.25 ||
                offset > Height && Math.Abs(Left.Bounds.Right - previous.Left.Bounds.Right) > Height * 0.5)
                return false;

            if (IsWide || previous.IsWide)
                Right.StartsColumn = previous.Right.StartsColumn = true;

            // 正文行尾的短词也会对齐。较疏的行距与连续三行重复的列起点才支持窄按钮、表格项。
            if (distance >= Height * 1.3 && overlap >= Height * 0.75 && offset <= Height * 0.5)
            {
                PreviousRow = previous;
                if (previous.PreviousRow is { } first)
                {
                    first.MarkTable();
                    previous.MarkTable();
                    MarkTable();
                }
            }
            return true;
        }

        private void MarkTable()
        {
            Right.StartsColumn = true;
            Left.TableHeight = Right.TableHeight = Height;
        }
    }

    private static List<List<LayoutItem>> SplitRow(List<LayoutItem> row, bool fromWords = false)
    {
        MarkMenuLabels(row);
        var parts = new List<List<LayoutItem>>();
        var start = 0;
        for (var i = 1; i < row.Count; i++)
        {
            var left = row[i - 1];
            var right = row[i];
            var height = (left.Bounds.Height + right.Bounds.Height) / 2;
            var gap = right.Bounds.Left - left.Bounds.Right;
            var maxGap = Math.Clamp(Math.Min(left.Bounds.Width, right.Bounds.Width) * 0.75, height * 1.25, height * 2);
            if (left.BreakAfter != OcrBreakType.LineBreak && !left.IsMenuLabel && !right.IsMenuLabel && !right.StartsColumn &&
                !(left.IsProviderCell && right.IsProviderCell && gap >= height * 0.35) &&
                (fromWords ? gap < height * 1.25 : gap <= maxGap))
                continue;
            parts.Add(row[start..i]);
            start = i;
        }
        parts.Add(start == 0 ? row : row[start..]);
        return parts;
    }

    private static void MarkMenuLabels(IReadOnlyList<LayoutItem> items)
    {
        // 用同一行内连续的短标签判断菜单。某两个相邻按钮可能很近，普通逐词 OCR 则通常全行紧排。
        var start = 0;
        while (start < items.Count)
        {
            if (!IsLabel(items[start]))
            {
                start++;
                continue;
            }

            var end = start + 1;
            var maxGap = 0d;
            while (end < items.Count && !items[end].StartsColumn && IsLabel(items[end]))
            {
                var left = items[end - 1].Bounds;
                var right = items[end].Bounds;
                var gap = (right.Left - left.Right) / ((left.Height + right.Height) / 2);
                if (gap is < 0.08 or > 2)
                    break;
                maxGap = Math.Max(maxGap, gap);
                end++;
            }

            if (end - start >= 3 && maxGap >= 0.5)
            {
                for (var i = start; i < end; i++)
                    items[i].IsMenuLabel = true;
            }
            start = end;
        }

        static bool IsLabel(LayoutItem item) => item.Bounds.Width <= item.Bounds.Height * 6 &&
            (StartsWithUpperLatin(item.Text) || TextHelper.IsCjk(item.Text[0])) &&
            CountWords(item.Text) <= 2 && !HasSentenceEnding(item.Text);
    }

    private static Dictionary<OcrContent, List<LayoutItem>> PrepareSections(
        IEnumerable<OcrContent> lines, List<OcrRegion>? regions = null)
    {
        var result = new Dictionary<OcrContent, List<LayoutItem>>();
        var candidates = lines.Where(line => line.Words.Count > 1).Select(LayoutItem.TryCreate).OfType<LayoutItem>().ToList();
        foreach (var (group, axis) in NormalizeDirections(candidates))
        {
            var valid = new List<(OcrContent Line, List<LayoutItem> Words)>();
            foreach (var item in group.OrderBy(item => item.Bounds.CenterY))
            {
                if (ReadWords(item, axis) is { } words)
                    valid.Add((item.Content, words));
            }

            MarkColumnBoundaries(valid.Select(row => row.Words).ToList());
            foreach (var (line, words) in valid)
            {
                var parts = SplitRow(words, fromWords: true);
                if (parts.Count < 2)
                    continue;

                var sections = new List<LayoutItem>(parts.Count);
                foreach (var part in parts)
                {
                    var first = part[0];
                    var last = part[^1];
                    var content = new OcrContent
                    {
                        Text = line.Text[first.Index..(last.Index + last.Text.Length)],
                        BoxPoints = part.Count == 1 ? CloneBoxPoints(first.Content.BoxPoints)
                            : CreateBoxPoints(Bounds.Union(part.Select(word => word.Bounds)), axis),
                        RecognitionConfidence = part.Count == 1 ? first.Content.RecognitionConfidence : null,
                        IsVertical = line.IsVertical,
                        BreakAfter = last == words[^1] ? GetBreakAfter(line) : last.BreakAfter,
                        Words = part.Select(word => word.Content).ToList()
                    };
                    var section = LayoutItem.TryCreate(content, first.Index)!;
                    section.StartsColumn = sections.Count > 0;
                    section.IsMenuLabel = first.IsMenuLabel;
                    section.TableHeight = part.Max(word => word.TableHeight);
                    sections.Add(section);
                }
                result[line] = sections;
            }
        }

        // 服务商把多个同排单元格放入同一段时才拆解 TABLE。保留单个单元格内原有的多行段落。
        foreach (var region in regions ?? [])
        {
            if (!string.Equals(region.BlockType, "TABLE", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var paragraph in region.Paragraphs)
            {
                if (paragraph.Lines.Count < 2)
                    continue;
                var cells = paragraph.Lines.Select(LayoutItem.TryCreate).OfType<LayoutItem>().ToList();
                if (cells.Count != paragraph.Lines.Count || !BuildVisualRows(cells).Any(row => row.Count > 1))
                    continue;
                foreach (var cell in cells)
                {
                    result.TryAdd(cell.Content, [cell]);
                    foreach (var part in result[cell.Content])
                        part.IsProviderCell = true;
                }
            }
        }
        return result;
    }

    private static List<LayoutItem>? ReadWords(LayoutItem line, Vector axis)
    {
        // 仅使用能与原行逐字核对的同行词框。记录原文偏移，切分时保留项内标点、空格及同文词。
        var words = new List<LayoutItem>(line.Content.Words.Count);
        var text = line.Content.Text;
        var offset = 0;
        foreach (var content in line.Content.Words)
        {
            while (offset < text.Length && char.IsWhiteSpace(text[offset]))
                offset++;
            var word = LayoutItem.TryCreate(content, offset);
            if (word == null || !text.AsSpan(offset).StartsWith(word.Text, StringComparison.Ordinal))
                return null;

            word.Project(axis);
            if (RowOverlap(line.Bounds, word.Bounds) == 0 ||
                word.Bounds.CenterX < line.Bounds.Left || word.Bounds.CenterX > line.Bounds.Right ||
                words.Count > 0 && word.Bounds.Left < words[^1].Bounds.Left)
                return null;
            offset += word.Text.Length;
            words.Add(word);
        }
        return text.AsSpan(offset).IsWhiteSpace() ? words : null;
    }

    private static List<LayoutItem>? SplitEmbeddedNumberedList(LayoutItem item)
    {
        if (!item.Text.Contains('\n') && !item.Text.Contains('\r'))
            return null;
        var lines = item.Text.ReplaceLineEndings("\n").Split('\n');
        var starts = new List<int>();
        var previous = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!TryGetOrderedListNumber(lines[i], out var number))
                continue;
            if (starts.Count == 0 ? i != 0 : number != previous + 1)
                return null;
            starts.Add(i);
            previous = number;
        }
        if (starts.Count < 2)
            return null;

        // 仅有整块坐标的连续编号列表按原始行数分配范围，续行随所属条目保留。
        var result = new List<LayoutItem>();
        starts.Add(lines.Length);
        for (var i = 1; i < starts.Count; i++)
        {
            var first = starts[i - 1];
            var end = starts[i];
            var text = lines[first..end].Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.Trim()).ToList();
            var bounds = item.Bounds;
            var content = new OcrContent
            {
                Text = JoinTextWithSpacing(text.Select(part => (part, OcrBreakType.None))),
                BreakAfter = end == lines.Length ? item.BreakAfter : OcrBreakType.LineBreak,
                BoxPoints = CreateBoxPoints(bounds with
                {
                    Top = bounds.Top + bounds.Height * first / lines.Length,
                    Bottom = bounds.Top + bounds.Height * end / lines.Length
                })
            };
            if (LayoutItem.TryCreate(content, item.Index) is not { } part)
                return null;
            result.Add(part);
        }
        return result;
    }

    private sealed class LineSegment
    {
        internal LineSegment(List<LayoutItem> items, int rowCount)
        {
            Items = items;
            Bounds = Bounds.Union(items.Select(item => item.Bounds));
            Text = JoinLineText(items);
            HasRowPeers = rowCount > 1;
            IsListItem = IsListStart(Text);
            IsVerticalCjk = Math.Abs(items[0].Baseline.Y) > Math.Abs(items[0].Baseline.X) && Text.Any(TextHelper.IsCjk);
            IsTableCell = items[0].IsProviderCell;
            IsCompactLabel = !IsVerticalCjk && Text.Length <= 3 && Text.All(TextHelper.IsCjk);
            if (!HasRowPeers || IsVerticalCjk || IsListItem || HasSentenceEnding(Text))
                return;

            // 短标签可由同行关系辨认，较长的功能项还需多行重复结构支持。
            var words = CountWords(Text);
            IsCompactLabel |= words <= 3 && Text.Length <= 32 && Bounds.Width <= Bounds.Height * 7;
            var height = items.Max(item => item.TableHeight);
            var width = Bounds.Width / Math.Max(height, Bounds.Height);
            IsTableCell |= height > 0 && (rowCount >= 3
                    ? words <= 6 && Text.Length <= 72 && width <= 18
                    : words <= 3 && Text.Length <= 48 && width <= 12);
        }

        internal List<LayoutItem> Items { get; }
        internal Bounds Bounds { get; }
        internal string Text { get; }
        internal bool HasRowPeers { get; }
        internal bool IsMenuLabel => Items[0].IsMenuLabel;
        internal bool IsTableCell { get; }
        internal bool IsCompactLabel { get; }
        internal bool IsListItem { get; }
        internal bool IsVerticalCjk { get; }
        internal OcrBreakType BreakAfter => Items[^1].BreakAfter;
    }

    private sealed class LayoutItem(OcrContent content, Bounds bounds, int index)
    {
        internal OcrContent Content { get; } = content;
        internal Bounds Bounds { get; private set; } = bounds;
        internal Vector Baseline { get; } = OcrReadingBox.From(content).Baseline;
        internal int Index { get; } = index;
        internal string Text { get; } = content.Text.Trim();
        internal OcrBreakType BreakAfter { get; set; } = GetBreakAfter(content);
        internal bool IsMenuLabel { get; set; }
        internal bool StartsColumn { get; set; }
        internal bool IsProviderCell { get; set; }
        internal double TableHeight { get; set; }

        internal static LayoutItem? TryCreate(OcrContent content, int index) =>
            !string.IsNullOrWhiteSpace(content.Text) && Bounds.TryFrom(content.BoxPoints) is { } bounds
                ? new LayoutItem(content, bounds, index) : null;

        internal void Project(Vector axis)
        {
            // X 沿基线，Y 沿顺时针法向。竖排的下一列自然位于原图左侧。
            var points = Content.BoxPoints;
            Bounds = new Bounds(
                points.Min(p => p.X * axis.X + p.Y * axis.Y),
                points.Min(p => p.Y * axis.X - p.X * axis.Y),
                points.Max(p => p.X * axis.X + p.Y * axis.Y),
                points.Max(p => p.Y * axis.X - p.X * axis.Y));
        }
    }
}
