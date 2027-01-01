using STranslate.Helpers;
using System.Drawing;
using System.Runtime.InteropServices;
using Windows.Win32.UI.Accessibility;
using static Windows.Win32.UI.Accessibility.UIA_PROPERTY_ID;
using static Windows.Win32.UI.Accessibility.UIA_CONTROLTYPE_ID;

namespace STranslate.Services;

/// <summary>只保存来源和可见位置，不保留文本或跨线程的 COM 对象。</summary>
internal sealed record SelectionProof(string Source, Rectangle First, Rectangle Last, int Lines)
{
    internal string? Restriction { get; init; }
    internal (string? Down, string? Up) DataItems { get; init; }
    internal int LayoutTolerance { get; init; } = 2;

    // 同一来源、相同版式，只容许整组选区的微小平移，不接受另一行或长度变化。
    internal bool IsSameSelection(SelectionProof other)
    {
        if (Source != other.Source || Restriction != other.Restriction || DataItems != other.DataItems ||
            Lines != other.Lines || First.Size != other.First.Size || Last.Size != other.Last.Size)
            return false;
        var dx = (long)First.X - other.First.X;
        var dy = (long)First.Y - other.First.Y;
        var limit = Math.Min(LayoutTolerance, other.LayoutTolerance);
        return Math.Abs(dx) <= limit && Math.Abs(dy) <= limit &&
               Last.X - other.Last.X == dx && Last.Y - other.Last.Y == dy;
    }
}

internal readonly record struct SelectionGesture(Point Down, Point Up, nint Window, long ReleasedAt)
{
    internal const int StartLimitMs = 250;
    internal bool CanStartLookup(int delayMs = 0)
    {
        var age = Environment.TickCount64 - ReleasedAt;
        return age >= 0 && age + delayMs < StartLimitMs;
    }
}

internal sealed record SelectionMatch(SelectionProof Proof, string? Text = null);

/// <summary>在鼠标实际命中的控件路径上确认选区，点击时才读同一选区的文字。</summary>
internal static class MouseSelectionProbe
{
    private const int MaxDepth = 40;
    private const int GestureToleranceDip = 6;
    private const int StaleRangeRetryMs = 65;
    private const int LayoutRetryMs = 45;
    private static readonly int[] TextRetryIntervalsMs = [32, 48, 72];
    private enum Retry { None, Empty, Mismatch }

    internal static Task<SelectionMatch?> InspectAsync(
        SelectionGesture gesture, SelectionProof? expected, CancellationToken cancellation) =>
        Task.Run(() => Inspect(gesture, expected, cancellation), cancellation);

    private static SelectionMatch? Inspect(SelectionGesture gesture, SelectionProof? expected, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var automation = (IUIAutomation)new CUIAutomation();
        return InspectAt(gesture, expected, cancellation, automation,
            (point, cache) => automation.ElementFromPointBuildCache(point, cache));
    }

    internal static SelectionMatch? InspectAt(SelectionGesture gesture, SelectionProof? expected,
        CancellationToken cancellation, IUIAutomation automation,
        Func<Point, IUIAutomationCacheRequest, IUIAutomationElement?> hitTest)
    {
        cancellation.ThrowIfCancellationRequested();
        var cache = CreateCache(automation);
        var dpi = Win32Helper.GetDpiScaleForPhysicalPoint(gesture.Up.X, gesture.Up.Y);
        var tolerance = (int)Math.Ceiling(GestureToleranceDip * dpi.DpiScaleX);
        var preview = expected == null;
        if (!InSource(gesture) || (preview && !gesture.CanStartLookup())) return null;
        var hit = hitTest(gesture.Up, cache);
        cancellation.ThrowIfCancellationRequested();
        if (hit == null || !InSource(gesture)) return null;

        var path = Resolve(automation, hit, cache, cancellation);
        if (path.Source == null && !path.AllowsStartLookup) return null;

        // 只有落点为普通留白时，才需要在开始时限内从起点寻找来源。
        // 已命中选区时，核对起点属于本次读取，即使定位较慢也不能跳过。
        var useStart = path.AllowsStartLookup;
        var items = (Down: path.DataItem, Up: path.DataItem);
        bool CheckEndpoints()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!InSource(gesture)) return false;
            if (gesture.Down == gesture.Up) return !useStart;
            if (useStart && preview && !gesture.CanStartLookup()) return false;

            var start = hitTest(gesture.Down, cache);
            cancellation.ThrowIfCancellationRequested();
            if (start == null || !InSource(gesture) || start.CachedProcessId != hit.CachedProcessId) return false;
            var origin = Resolve(automation, start, cache, cancellation);
            if (!path.AcceptsOrigin(origin, (a, b) => automation.CompareElements(a, b))) return false;
            items.Down = origin.DataItem;
            if (useStart) (path, hit) = (origin, start);
            cancellation.ThrowIfCancellationRequested();
            return InSource(gesture);
        }

        // 点击前必须确认两端。普通预览先核对形状，避免空选区也查询第二条路径。
        var checkFirst = useStart || !preview;
        if (checkFirst && !CheckEndpoints()) return null;
        if (path.Source is not { } source) return null;

        var probableText = hit.CachedControlType is UIA_TextControlTypeId or UIA_EditControlTypeId
            or UIA_DataItemControlTypeId or UIA_HyperlinkControlTypeId;
        for (int attempt = 0; ; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!InSource(gesture) || (attempt > 0 && !gesture.CanStartLookup())) return null;
            var match = MatchRange(source, path.Restriction, hit, gesture, preview, tolerance, cancellation, out var retry);
            cancellation.ThrowIfCancellationRequested();
            if (match is { } selection)
            {
                if (!checkFirst && !CheckEndpoints()) return null;
                var proof = CreateProof(source, path.Restriction, items, selection.Lines, tolerance);
                cancellation.ThrowIfCancellationRequested();
                if (proof == null || !InSource(gesture)) return null;
                if (expected != null)
                    return expected.IsSameSelection(proof) ? ReadText(selection.Range, proof, cancellation) : null;

                // 慢页面返回时，原窗口仍可能在前台，但落点已被不抢焦点的窗口遮住。
                return gesture.Window == 0 || MouseOrigin.Capture(gesture.Up).Window == gesture.Window ? new(proof) : null;
            }
            if (!preview) return null;

            // 只复查同一来源，旧选区或非文字控件至多复查一次。
            var wait = retry switch
            {
                Retry.Mismatch when attempt == 0 => StaleRangeRetryMs,
                Retry.Empty when probableText && attempt < TextRetryIntervalsMs.Length => TextRetryIntervalsMs[attempt],
                Retry.Empty when attempt == 0 => LayoutRetryMs,
                _ => 0
            };
            if (wait == 0 || !gesture.CanStartLookup(wait) || cancellation.WaitHandle.WaitOne(wait)) return null;
        }
    }

    private static readonly UIA_PROPERTY_ID[] Properties =
    [
        UIA_ControlTypePropertyId, UIA_IsPasswordPropertyId, UIA_IsTextPatternAvailablePropertyId,
        UIA_IsSelectionPatternAvailablePropertyId, UIA_IsGridPatternAvailablePropertyId,
        UIA_IsRangeValuePatternAvailablePropertyId, UIA_ProcessIdPropertyId, UIA_AriaRolePropertyId
    ];

    private static bool InSource(SelectionGesture gesture) =>
        gesture.Window == 0 || Win32Helper.GetForegroundWindow() == gesture.Window;

    private static bool IsLayout(UIA_CONTROLTYPE_ID type) =>
        type is UIA_GroupControlTypeId or UIA_PaneControlTypeId or UIA_CustomControlTypeId;

    internal static bool IsBoundary(UIA_CONTROLTYPE_ID type, bool ownsSelection) =>
        ownsSelection || type is UIA_ButtonControlTypeId or UIA_SliderControlTypeId or UIA_ScrollBarControlTypeId or UIA_ThumbControlTypeId
            or UIA_TitleBarControlTypeId or UIA_MenuControlTypeId or UIA_MenuItemControlTypeId
            or UIA_DataGridControlTypeId or UIA_TreeControlTypeId
            or UIA_TabControlTypeId or UIA_TabItemControlTypeId
            or UIA_ProgressBarControlTypeId or UIA_HeaderControlTypeId or UIA_ToolBarControlTypeId
            or UIA_ComboBoxControlTypeId or UIA_CheckBoxControlTypeId or UIA_RadioButtonControlTypeId;

    internal static IUIAutomationCacheRequest CreateCache(IUIAutomation automation)
    {
        var cache = automation.CreateCacheRequest();
        foreach (var property in Properties)
            cache.AddProperty(property);
        return cache;
    }

    internal readonly record struct NodeInfo(UIA_CONTROLTYPE_ID Kind, bool HasText = false,
        bool OwnsSelection = false, bool Unsafe = false, string? WebRole = null);

    // 默认结果表示禁止继续。只有确认走完普通布局路径后才可回查另一个端点。
    internal readonly record struct SourcePath<T>(T? Source, T? Restriction = null,
        bool AllowsStartLookup = false, T? DataItem = null) where T : class
    {
        internal bool AcceptsOrigin(SourcePath<T> origin, Func<T, T, bool> same)
        {
            // 任一端是无归属留白，都不能证明它属于某个单元格或页签。
            if (AllowsStartLookup || origin.AllowsStartLookup)
                return (AllowsStartLookup ? origin : this) is { Source: not null, Restriction: null };
            if (Source == null || origin.Source == null || !same(Source, origin.Source)) return false;
            return Restriction == null ? origin.Restriction == null :
                origin.Restriction != null && same(Restriction, origin.Restriction);
        }
    }

    internal static SourcePath<IUIAutomationElement> Resolve(IUIAutomation automation, IUIAutomationElement element,
        IUIAutomationCacheRequest cache, CancellationToken token)
    {
        var walker = automation.ControlViewWalker;
        var pid = element.CachedProcessId;
        return FindOwner(element, e => walker.GetParentElementBuildCache(e, cache), e =>
        {
            token.ThrowIfCancellationRequested();
            if (e.CachedProcessId != pid || e.GetCachedPropertyValue(UIA_IsPasswordPropertyId) is not false)
                return new(default, Unsafe: true);

            var kind = e.CachedControlType;
            // 普通网页展示表格也可能声明网格能力，但没有独立的行列选择。
            var owns = e.GetCachedPropertyValue(UIA_IsSelectionPatternAvailablePropertyId) is true ||
                       e.GetCachedPropertyValue(UIA_IsRangeValuePatternAvailablePropertyId) is true ||
                       (kind != UIA_TableControlTypeId && e.GetCachedPropertyValue(UIA_IsGridPatternAvailablePropertyId) is true);
            var role = kind is UIA_DataGridControlTypeId or UIA_TabControlTypeId or UIA_TabItemControlTypeId or UIA_TableControlTypeId
                ? e.GetCachedPropertyValue(UIA_AriaRolePropertyId) as string : null;
            return new(kind, e.GetCachedPropertyValue(UIA_IsTextPatternAvailablePropertyId) is true, owns, WebRole: role);
        });
    }

    internal static SourcePath<T> FindOwner<T>(T start, Func<T, T?> parent, Func<T, NodeInfo> describe)
        where T : class
    {
        T? leaf = null, independent = null, cell = null, restriction = null, dataItem = null;
        // 普通表格可跨格拖选。记录端点所在的数据项，不把它当作独立网格的选区边界。
        SourcePath<T> Owned(T? source, T? scope = null) => new(source, scope, DataItem: scope == null ? dataItem : null);
        var layout = false;
        var visited = new HashSet<T>(ReferenceEqualityComparer.Instance);
        var current = start;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (!visited.Add(current)) return default;
            var node = describe(current);
            if (node.Unsafe) return default;
            if (depth == 0) layout = IsLayout(node.Kind);
            if (node.Kind == UIA_TextControlTypeId && node.HasText) independent ??= current;
            if (node.Kind == UIA_DataItemControlTypeId) dataItem ??= current;
            if (node.Kind is UIA_DataItemControlTypeId or UIA_TabItemControlTypeId) cell ??= current;

            if (cell != null && node.WebRole is "grid" or "tablist" or "tab")
                restriction = cell;
            else if (IsBoundary(node.Kind, node.OwnsSelection))
            {
                // 独立文字只能使用自己的选区，不能把上层页签当作文字的子节点。
                return node.Kind is UIA_ListControlTypeId or UIA_TabControlTypeId or UIA_TabItemControlTypeId
                    ? Owned(independent) : default;
            }

            if (node.Kind == UIA_EditControlTypeId) return node.HasText ? Owned(current, restriction) : default;
            if (node.Kind is UIA_DocumentControlTypeId or UIA_WindowControlTypeId)
            {
                if (node.HasText) return Owned(current, restriction);
                if (node.Kind == UIA_DocumentControlTypeId) return Owned(restriction == null ? leaf : independent);
                break;
            }
            if (node.HasText) leaf ??= current;
            if (depth + 1 == MaxDepth) return default;
            current = parent(current);
            if (current == null) break;
        }
        if (leaf != null) return Owned(restriction == null ? leaf : independent);
        return new(null, AllowsStartLookup: layout && cell == null);
    }

    private static (IUIAutomationTextRange Range, Rectangle[] Lines)? MatchRange(
        IUIAutomationElement source, IUIAutomationElement? restriction,
        IUIAutomationElement hit, SelectionGesture gesture, bool preview, int tolerance,
        CancellationToken token, out Retry retry)
    {
        retry = Retry.None;
        token.ThrowIfCancellationRequested();
        if (source.CurrentIsPassword ||
            source.GetCurrentPattern(UIA_PATTERN_ID.UIA_TextPatternId) is not IUIAutomationTextPattern pattern)
            return null;

        var ranges = pattern.GetSelection();
        if (ranges == null || ranges.Length == 0)
        {
            retry = Retry.Empty;
            return null;
        }

        // 多段不连续的选择无法唯一对应这次手势。
        if (ranges.Length != 1)
            return null;
        var range = ranges.GetElement(0);
        if (range == null || range.CompareEndpoints(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start,
                range, TextPatternRangeEndpoint.TextPatternRangeEndpoint_End) == 0)
        {
            retry = Retry.Empty;
            return null;
        }

        token.ThrowIfCancellationRequested();
        // 外层文档可能汇报嵌套密码框的范围，不能只检查文档本身。
        var enclosing = range.GetEnclosingElement();
        if (enclosing == null || enclosing.CurrentIsPassword) return null;
        token.ThrowIfCancellationRequested();
        var rectangles = GetRectangles(range);
        if (restriction != null)
        {
            var scope = pattern.RangeFromChild(restriction);
            const TextPatternRangeEndpoint left = TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start;
            const TextPatternRangeEndpoint right = TextPatternRangeEndpoint.TextPatternRangeEndpoint_End;
            if (scope == null) return null;
            // 浏览器可能短暂保留上一单元格的范围。仅复查相同来源，不更换控件或扩大边界。
            var bounds = restriction.CurrentBoundingRectangle;
            var start = range.CompareEndpoints(left, scope, left);
            if (!WithinScope(rectangles, Rectangle.FromLTRB(bounds.left, bounds.top, bounds.right, bounds.bottom),
                    start, range.CompareEndpoints(right, scope, right)))
            {
                retry = Retry.Mismatch;
                return null;
            }
        }
        if (rectangles.Length == 0 || (preview &&
            !MatchesGesture(rectangles, gesture.Down, gesture.Up, tolerance) &&
            !MatchesVectorText(hit, enclosing, rectangles, gesture, tolerance)))
        {
            retry = rectangles.Length == 0 ? Retry.Empty : Retry.Mismatch;
            return null;
        }
        return (range, rectangles);
    }

    private static SelectionProof? CreateProof(IUIAutomationElement source, IUIAutomationElement? restriction,
        (IUIAutomationElement? Down, IUIAutomationElement? Up) items, Rectangle[] rectangles, int tolerance)
    {
        // 滚动后另一单元格可能占据相同位置。只核对命中路径上的数据项，不绑定可能原位改写的文字节点。
        static string? RuntimeId(IUIAutomationElement? element) =>
            element?.GetCurrentPropertyValue(UIA_RuntimeIdPropertyId) is int[] { Length: > 0 } id ? string.Join('.', id) : null;

        if (RuntimeId(source) is not { } sourceId) return null;
        var scope = RuntimeId(restriction);
        var down = RuntimeId(items.Down);
        var up = ReferenceEquals(items.Down, items.Up) ? down : RuntimeId(items.Up);
        if ((restriction != null && scope == null) || (items.Down != null && down == null) || (items.Up != null && up == null))
            return null;
        return new(sourceId, rectangles[0], rectangles[^1], rectangles.Length)
        {
            Restriction = scope,
            DataItems = (down, up),
            LayoutTolerance = Math.Clamp(tolerance / 3, 1, 4)
        };
    }

    private static SelectionMatch? ReadText(IUIAutomationTextRange range, SelectionProof proof, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var value = range.GetText(-1);
        try
        {
            token.ThrowIfCancellationRequested();
            var text = value.AsSpan().Trim();
            return text.IsEmpty ? null : new(proof, text.ToString());
        }
        finally
        {
            Marshal.FreeBSTR(value);
        }
    }

    internal static bool WithinScope(Rectangle[] rectangles, Rectangle bounds, int start, int end)
    {
        // 部分提供程序把单元格暴露为单个嵌入对象。文字越过逻辑终点时要求起点一致。
        if (start < 0 || (start != 0 && end > 0) || rectangles.Length == 0 || bounds.Width <= 0 || bounds.Height <= 0)
            return false;
        bounds.Inflate(1, 1);
        return rectangles.All(bounds.Contains);
    }

    private static bool MatchesVectorText(IUIAutomationElement hit, IUIAutomationElement enclosing,
        Rectangle[] lines, SelectionGesture gesture, int tolerance)
    {
        // Chromium 中的 SVG 文字有时仅选区宽度被重复换算。必须同时命中实际文字，
        // 且图片内单行选区与文字同源、同一行；禁止拿整张图片或页面边界作为选区。
        if (lines.Length != 1 || hit.CachedControlType != UIA_TextControlTypeId ||
            enclosing.CurrentControlType != UIA_ImageControlTypeId) return false;
        var bounds = hit.CurrentBoundingRectangle;
        var text = Rectangle.FromLTRB(bounds.left, bounds.top, bounds.right, bounds.bottom);
        var selected = lines[0];
        return text.Width > 0 && selected.Width > text.Width &&
               Math.Abs(selected.Left - text.Left) <= 1 && Math.Abs(selected.Top - text.Top) <= 1 &&
               Math.Abs(selected.Height - text.Height) <= 1 &&
               MatchesGesture([text], gesture.Down, gesture.Up, tolerance);
    }

    internal static bool MatchesGesture(Rectangle[] lines, Point down, Point up, int tolerance)
    {
        var first = Array.FindIndex(lines, r => r.Width > 0 && r.Height > 0);
        if (first < 0) return false;
        var last = Array.FindLastIndex(lines, r => r.Width > 0 && r.Height > 0);
        var a = lines[first];
        var b = lines[last];

        // 双击直接落在实际文字上。只靠放大后的矩形很容易把旁边的按钮算成文字。
        if (down == up) return lines.Any(r => r.Width > 0 && r.Height > 0 && r.Contains(up));

        static bool SameRow(Rectangle row, Point p) => row.Top <= p.Y && p.Y < row.Bottom;
        // 不同字体或链接可能把同一行切成多个矩形。先比较纵向重叠，再判断覆盖宽度。
        var singleRow = true;
        for (var i = first + 1; i <= last; i++)
        {
            var part = lines[i];
            if (part.Width <= 0 || part.Height <= 0) continue;
            var overlap = Math.Min(part.Bottom, lines[first].Bottom) - Math.Max(part.Top, lines[first].Top);
            if (overlap * 2 < Math.Min(part.Height, lines[first].Height))
            {
                singleRow = false;
                break;
            }
            a = Rectangle.Union(a, part);
        }
        if (singleRow)
        {
            var left = Math.Min(down.X, up.X);
            var right = Math.Max(down.X, up.X);
            if (right <= a.Left || left >= a.Right)
                return false;

            // 起止位置应覆盖被选中的字。允许行两侧留白或一次有限的行末越界。
            // 整词吸附可向两端扩展。每端允许的内缩最多为选区宽度的三分之一，窄词可能只需拖过中间三分之一。
            var snap = Math.Min(a.Width / 4, a.Height * 2);
            var inset = Math.Min(Math.Max(Math.Max(tolerance, a.Height / 2), snap), a.Width / 3);
            if (left > a.Left + inset || right < a.Right - inset)
                return false;
            if (SameRow(a, down) && SameRow(a, up)) return true;
            // 两端都在行边留白时，至少一端与行对齐，另一端仅容许轻微漂移。
            if (left <= a.Left && right >= a.Right &&
                (SameRow(a, down) || SameRow(a, up)) &&
                Math.Min(down.Y, up.Y) >= a.Top - tolerance && Math.Max(down.Y, up.Y) <= a.Bottom + tolerance)
                return true;
            return (a.Contains(down) || a.Contains(up)) &&
                   Math.Abs(down.Y - up.Y) <= a.Height + tolerance;
        }

        a = lines[first];
        var rowHeight = Math.Min(a.Height, b.Height);
        if (Math.Abs((long)down.Y - up.Y) * 2 < rowHeight && Math.Abs((long)down.X - up.X) < rowHeight)
            return false;

        // 单行内短拖不能证明整段多行选区属于本次操作。允许自动滚屏后的中间行起点。
        var (start, end) = down.Y <= up.Y ? (down, up) : (up, down);
        if (SameRow(a, start) && SameRow(b, end))
            return a.Contains(start) || b.Contains(end) ||
                   (start.X <= a.Left && end.X >= b.Right) || (start.X >= a.Right && end.X <= b.Left);
        if (SameRow(a, start) && start.X >= a.Left - tolerance && start.X <= a.Left &&
            end.X >= b.Right && end.Y >= b.Bottom && end.Y <= b.Bottom + tolerance) return true;
        if (a.Contains(start) && end.Y >= b.Bottom && end.Y <= b.Bottom + b.Height + tolerance) return true;
        if (b.Contains(end) && start.Y < a.Top && start.Y >= a.Top - a.Height - tolerance) return true;
        return (SameRow(b, end) && lines.Any(r => r.Top < b.Top && r.Contains(start))) ||
               (SameRow(a, start) && lines.Any(r => r.Top > a.Top && r.Contains(end)));
    }

    private static unsafe Rectangle[] GetRectangles(IUIAutomationTextRange range)
    {
        var array = (nint)range.GetBoundingRectangles();
        if (array == 0)
            return [];
        try
        {
            if (SafeArrayGetDim(array) != 1 || SafeArrayGetElemsize(array) != sizeof(double) ||
                SafeArrayGetLBound(array, 1, out var lower) != 0 || SafeArrayGetUBound(array, 1, out var upper) != 0)
                return [];
            var length = (long)upper - lower + 1;
            if (length is <= 0 or > 16384 || length % 4 != 0 || SafeArrayAccessData(array, out var data) != 0)
                return [];
            try
            {
                var values = new ReadOnlySpan<double>((void*)data, (int)length);
                var result = new Rectangle[length / 4];
                for (var i = 0; i < result.Length; i++)
                {
                    var line = values.Slice(i * 4, 4);
                    // 拒绝损坏的范围，避免无穷大、非数字和溢出坐标变成有效的屏幕位置。
                    foreach (var value in line)
                        if (!double.IsFinite(value) || Math.Abs(value) > int.MaxValue / 4) return [];
                    if (line[2] < 0 || line[3] < 0) return [];
                    result[i] = new Rectangle((int)Math.Round(line[0]), (int)Math.Round(line[1]),
                        (int)Math.Round(line[2]), (int)Math.Round(line[3]));
                }
                return Array.FindIndex(result, r => r.Width <= 0 || r.Height <= 0) < 0
                    ? result : Array.FindAll(result, r => r.Width > 0 && r.Height > 0);
            }
            finally { SafeArrayUnaccessData(array); }
        }
        finally { SafeArrayDestroy(array); }
    }

    [DllImport("oleaut32.dll")] private static extern uint SafeArrayGetDim(nint array);
    [DllImport("oleaut32.dll")] private static extern uint SafeArrayGetElemsize(nint array);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetUBound(nint array, uint dimension, out int bound);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetLBound(nint array, uint dimension, out int bound);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayAccessData(nint array, out nint data);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayUnaccessData(nint array);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayDestroy(nint array);
}
