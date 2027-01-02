/*
 * 根据 hiroi-sora 的 GapTree 排序算法移植，使用投影后的行段坐标。
 * https://github.com/hiroi-sora/GapTree_Sort_Algorithm/blob/281987caf36a9f5a7b40e8fcb690a7634502cab4/gap_tree.py
 *
 * MIT License
 *
 * Copyright (c) 2024 hiroi-sora
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */

using System.Windows;

namespace STranslate.Core;

internal static class GapTree
{
    private readonly record struct Line(int Index, Rect Bounds);
    private readonly record struct Gap(double Left, double Right, int Start);

    private sealed class Row(Line[] lines)
    {
        internal Line[] Lines { get; } = lines;
        internal List<Gap> Starts { get; } = [];
        internal List<double> Ends { get; } = [];
    }

    private sealed class Node(double left, double right)
    {
        internal double Left { get; } = left;
        internal double Right { get; } = right;
        internal List<Line> Lines { get; } = [];
        internal List<Node> Children { get; } = [];
    }

    /// <summary>按投影坐标建树，按阅读顺序返回每个区域的原始行段。</summary>
    internal static IEnumerable<List<T>> Regions<T>(IReadOnlyList<T> lines, Func<T, Rect> getBounds)
    {
        var ordered = lines.Select((line, index) => new Line(index, getBounds(line)))
            .OrderBy(line => line.Bounds.Top).ToArray();
        var root = BuildTree(FindCuts(ordered));
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            if (node.Lines.Count != 0)
                yield return node.Lines.OrderBy(line => line.Bounds.Top).Select(line => lines[line.Index]).ToList();
            foreach (var child in node.Children.OrderBy(child => child.Left).Reverse())
                stack.Push(child);
        }
    }

    private static List<Row> FindCuts(Line[] lines)
    {
        var rows = new List<Row>();
        var active = new List<Gap>();
        for (var i = 0; i < lines.Length;)
        {
            // 输入已按顶边排序，固定首个行段的底边，避免相交的高框一路扩张。
            var first = i++;
            var bottom = lines[first].Bounds.Bottom;
            while (i < lines.Length && lines[i].Bounds.Top <= bottom)
                i++;
            var row = new Row(lines[first..i].OrderBy(line => line.Bounds.Left).ToArray());
            var next = new List<Gap>();
            var cursor = 0;
            var extended = false;
            foreach (var gap in Gaps(row.Lines, rows.Count))
            {
                // 两组空白各自互不相交，沿 X 轴同时扫描。旧空白可分叉，新空白也可延续多条竖切线。
                var found = false;
                while (cursor < active.Count && active[cursor].Left <= gap.Right)
                {
                    var cut = active[cursor];
                    if (cut.Right >= gap.Left)
                    {
                        next.Add(new Gap(Math.Max(cut.Left, gap.Left), Math.Min(cut.Right, gap.Right), cut.Start));
                        extended = found = true;
                    }
                    if (cut.Right > gap.Right)
                        break;
                    if (!extended)
                    {
                        rows[cut.Start].Starts.Add(cut);
                        row.Ends.Add(cut.Left);
                    }
                    cursor++;
                    extended = false;
                }
                if (!found)
                    next.Add(gap);
            }
            rows.Add(row);
            active = next;
        }

        foreach (var cut in active)
            rows[cut.Start].Starts.Add(cut);
        return rows;
    }

    private static IEnumerable<Gap> Gaps(Line[] lines, int row)
    {
        // 以无穷远作为两侧页边界，负坐标和缩放后的极窄文字同样适用。
        var start = double.NegativeInfinity;
        foreach (var line in lines)
        {
            var bounds = line.Bounds;
            if (bounds.Left > start)
                yield return new Gap(start, bounds.Left, row);
            // 退化投影也占一个可表示的区间，防止其两侧的切线重合。
            start = Math.Max(start, bounds.Right > bounds.Left ? bounds.Right : Math.BitIncrement(bounds.Left));
        }
        yield return new Gap(start, double.PositiveInfinity, row);
    }

    private static Node BuildTree(List<Row> rows)
    {
        var root = new Node(double.NegativeInfinity, double.PositiveInfinity);
        var cuts = new SortedDictionary<double, double>();
        var previous = new Dictionary<(double, double), Node>();
        var history = new List<Node>();
        var opened = new List<Node>();
        foreach (var row in rows)
        {
            // 只记录切线的起止行，无需把跨越大段留白的切线复制到每一行。
            foreach (var end in row.Ends)
                cuts.Remove(end);
            foreach (var cut in row.Starts)
                cuts.Add(cut.Left, cut.Right);

            var current = new Dictionary<(double, double), Node>();
            var left = double.NegativeInfinity;
            var index = 0;
            foreach (var (right, nextLeft) in cuts)
            {
                // 两条相邻切线的内侧边界都延续时，即使本行该栏缺字也保留原节点。
                previous.TryGetValue((left, right), out var node);
                while (index < row.Lines.Length && row.Lines[index].Bounds.Left < right)
                {
                    if (node == null)
                    {
                        // 每行的栏互斥。取右边界内侧，最近覆盖它的上方节点即父节点。
                        var parent = history.FindLast(n => n.Left < right && right <= n.Right) ?? root;
                        node = new Node(left, right);
                        parent.Children.Add(node);
                        opened.Add(node);
                    }
                    node.Lines.Add(row.Lines[index++]);
                }
                if (node != null)
                    current.Add((left, right), node);
                left = nextLeft;
            }
            history.AddRange(opened);
            opened.Clear();
            previous = current;
        }
        return root;
    }
}
