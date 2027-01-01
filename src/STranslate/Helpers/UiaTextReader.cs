using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32.UI.Accessibility;

namespace STranslate.Helpers;

/// <summary>
/// 通过 Windows UI Automation COM 接口读取焦点元素或其所在文档的文字选区。
/// </summary>
internal sealed class UiaTextReader(Func<string?>? readSelection = null)
{
    private const int MaxWaitMs = 250;
    private const int MaxDepth = 64;
    private readonly SemaphoreSlim _readLock = new(1, 1);

    internal readonly record struct Result(string? Text, bool IsPassword = false)
    {
        internal bool CanFallback => !IsPassword && string.IsNullOrEmpty(Text);
    }

    public async Task<string?> TryGetSelectedTextAsync(int timeout, CancellationToken cancellation = default) =>
        (await TryReadAsync(timeout, cancellation).ConfigureAwait(false)).Text;

    internal async Task<Result> TryReadAsync(int timeout, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeout);

        // 超时不能中断 UIA 跨进程调用；上次读取未结束时跳过，避免堆积后台任务。
        if (!_readLock.Wait(0, cancellation))
            return default;

        var readTask = Task.Run(() => ReadOnWorker(cancellation));
        try
        {
            return await readTask.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(timeout, MaxWaitMs)), cancellation)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return default;
        }
    }

    private Result ReadOnWorker(CancellationToken cancellation)
    {
        try
        {
            if (cancellation.IsCancellationRequested)
                return default;

            using var activity = App.BeginActivity();
            // 线程池使用 MTA，UIA 对象只在该线程内创建和访问。
            var result = readSelection == null ? ReadFocusedSelection() : new Result(readSelection());
            var text = result.Text?.Trim();
            return result with { Text = string.IsNullOrEmpty(text) ? null : text };
        }
        catch (Exception)
        {
            // 不支持 TextPattern、元素失效或目标程序拒绝访问时由调用方回退。
            return default;
        }
        finally
        {
            _readLock.Release();
        }
    }

    private static Result ReadFocusedSelection()
    {
        var automation = (IUIAutomation)new CUIAutomation();
        return ReadSelectionResult(automation, automation.GetFocusedElement());
    }

    /// <summary>
    /// 只返回正文。需要决定是否回退到模拟复制时，必须使用带密码标记的结果。
    /// </summary>
    internal static string? ReadSelection(IUIAutomation automation, IUIAutomationElement? element) =>
        ReadSelectionResult(automation, element).Text;

    internal static Result ReadSelectionResult(IUIAutomation automation, IUIAutomationElement? element)
    {
        if (element == null) return default;
        if (element.CurrentIsPassword) return new(null, IsPassword: true);

        bool passwordParent = false;
        IUIAutomationElement? Parent(IUIAutomationElement current)
        {
            var parent = automation.ControlViewWalker.GetParentElement(current);
            if (parent == null || !parent.CurrentIsPassword) return parent;
            passwordParent = true;
            return null;
        }

        var source = FindSelectionSource(
            element, Parent,
            current => current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsTextPatternAvailablePropertyId) is true,
            current => current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsSelectionPatternAvailablePropertyId) is true ||
                       current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsGridPatternAvailablePropertyId) is true ||
                       current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsRangeValuePatternAvailablePropertyId) is true);
        if (passwordParent) return new(null, IsPassword: true);
        if (source?.GetCurrentPattern(UIA_PATTERN_ID.UIA_TextPatternId) is not IUIAutomationTextPattern pattern)
            return default;

        var ranges = pattern.GetSelection();
        if (ranges == null)
            return default;

        // 焦点可能停在外层文档。先检查所有片段，再读取正文，避免混合选区泄露部分内容。
        var count = ranges.Length;
        var selection = new List<IUIAutomationTextRange>();
        for (var index = 0; index < count; index++)
        {
            var range = ranges.GetElement(index);
            if (range == null) return default;
            if (IsPasswordRange(range)) return new(null, IsPassword: true);
            selection.Add(range);
        }

        var text = new StringBuilder();
        foreach (var range in selection)
        {
            var rangeText = range.GetText(-1);
            try
            {
                text.Append(rangeText.AsSpan());
            }
            finally
            {
                // GetText 返回的 BSTR 由调用方释放。
                Marshal.FreeBSTR(rangeText);
            }
        }

        return new(text.Length == 0 ? null : text.ToString());
    }

    private static bool IsPasswordRange(IUIAutomationTextRange range)
    {
        try
        {
            return range.GetEnclosingElement() is { } owner && owner.CurrentIsPassword;
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException ||
            ex is COMException { HResult: unchecked((int)0x80004001) or unchecked((int)0x80040204) })
        {
            // 部分提供程序不支持查询所属元素。保留原有的普通取词行为。
            return false;
        }
    }

    /// <summary>
    /// 网页中的焦点常落在包含文字的可聚焦容器或按钮上，这类元素不支持 TextPattern，
    /// 选区由所在文档提供，因此从焦点元素开始向上查找最近的支持 TextPattern 的元素。
    /// 表格、列表等控件有自己的选区，复制的是其中选中的项；查找到这类控件时停止，
    /// 避免读到外层文本控件中残留的选区。
    /// </summary>
    internal static T? FindSelectionSource<T>(
        T element, Func<T, T?> getParent, Func<T, bool> hasTextPattern, Func<T, bool> hasOwnSelection)
        where T : class
    {
        // 异常提供程序可能把父节点指回子节点，或每次都返回新包装对象。
        var visited = new HashSet<T>(ReferenceEqualityComparer.Instance);
        for (var current = element; current != null; current = getParent(current))
        {
            if (!visited.Add(current)) return null;
            if (hasTextPattern(current))
                return current;

            if (visited.Count >= MaxDepth || hasOwnSelection(current))
                return null;
        }

        return null;
    }
}
