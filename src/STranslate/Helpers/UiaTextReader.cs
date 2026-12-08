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
    private readonly SemaphoreSlim _readLock = new(1, 1);

    public async Task<string?> TryGetSelectedTextAsync(int timeout, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeout);

        // 超时不能中断 UIA 跨进程调用；上次读取未结束时跳过，避免堆积后台任务。
        if (!_readLock.Wait(0, cancellation))
            return null;

        var readTask = Task.Run(() => ReadOnWorker(cancellation));
        try
        {
            return await readTask.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(timeout, MaxWaitMs)), cancellation)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private string? ReadOnWorker(CancellationToken cancellation)
    {
        try
        {
            if (cancellation.IsCancellationRequested)
                return null;

            // 线程池使用 MTA，UIA 对象只在该线程内创建和访问。
            var text = (readSelection ?? ReadFocusedSelection)()?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception)
        {
            // 不支持 TextPattern、元素失效或目标程序拒绝访问时由调用方回退。
            return null;
        }
        finally
        {
            _readLock.Release();
        }
    }

    private static string? ReadFocusedSelection()
    {
        var automation = (IUIAutomation)new CUIAutomation();
        return ReadSelection(automation, automation.GetFocusedElement());
    }

    /// <summary>
    /// 从指定元素开始查找选区来源并读取选区；找不到时返回 null，由调用方回退到模拟复制。
    /// </summary>
    internal static string? ReadSelection(IUIAutomation automation, IUIAutomationElement? element)
    {
        if (element == null || element.CurrentIsPassword)
            return null;

        var source = FindSelectionSource(
            element,
            automation.ControlViewWalker.GetParentElement,
            current => current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsTextPatternAvailablePropertyId) is true,
            current => current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsSelectionPatternAvailablePropertyId) is true ||
                       current.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsGridPatternAvailablePropertyId) is true);
        if (source?.GetCurrentPattern(UIA_PATTERN_ID.UIA_TextPatternId) is not IUIAutomationTextPattern pattern)
            return null;

        var ranges = pattern.GetSelection();
        if (ranges == null)
            return null;

        var text = new StringBuilder();
        var count = ranges.Length;
        for (var index = 0; index < count; index++)
        {
            var range = ranges.GetElement(index);
            if (range == null)
                return null;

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

        return text.Length == 0 ? null : text.ToString();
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
        for (var current = element; current != null; current = getParent(current))
        {
            if (hasTextPattern(current))
                return current;

            if (hasOwnSelection(current))
                return null;
        }

        return null;
    }
}
