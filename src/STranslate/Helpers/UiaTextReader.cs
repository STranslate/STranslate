using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32.UI.Accessibility;

namespace STranslate.Helpers;

/// <summary>
/// 通过 Windows UI Automation COM 接口读取焦点元素或其所在文档的文字选区。
/// </summary>
internal sealed class UiaTextReader(Func<string?>? readSelection = null, int maxWaitMs = 250)
{
    private const int RetryDelayMs = 45;
    private const int MaxStuckReads = 2;
    private const long StuckReadResetMs = 10_000;
    private const int MaxAncestorDepth = 24;
    private const int MaxDocumentProbeCount = 6;
    private readonly int _maxWaitMs = Math.Max(1, maxWaitMs);
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly object _stuckLock = new();
    private int _inFlightCount;
    private long _lastReadStartTick;

    public Task<string?> TryGetSelectedTextAsync(int timeout, CancellationToken cancellation = default)
        => TryReadAsync(readSelection ?? ReadFocusedSelection, timeout, cancellation);

    public Task<string?> TryGetSelectedTextAtPointAsync(int x, int y, int timeout, CancellationToken cancellation = default)
        => TryReadAsync(readSelection ?? (() => ReadSelectionWithRetry(x, y, cancellation)), timeout, cancellation);

    private async Task<string?> TryReadAsync(Func<string?> reader, int timeout, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeout);

        // 超时不能中断 UIA 跨进程调用；若默认读取挂死超过 10s，则允许有限并发以免永久阻断后续探测。
        var ownsLock = _readLock.Wait(0, cancellation);
        if (!ownsLock)
        {
            if (readSelection != null || !TryAcquireStuckFallbackSlot())
                return null;
        }
        else
        {
            lock (_stuckLock)
            {
                _inFlightCount++;
                _lastReadStartTick = Environment.TickCount64;
            }
        }

        var readTask = Task.Run(() => ReadOnWorker(reader, ownsLock, cancellation));
        try
        {
            return await readTask.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(timeout, _maxWaitMs)), cancellation)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private bool TryAcquireStuckFallbackSlot()
    {
        lock (_stuckLock)
        {
            if (_inFlightCount >= MaxStuckReads ||
                Environment.TickCount64 - _lastReadStartTick < StuckReadResetMs)
            {
                return false;
            }

            _inFlightCount++;
            _lastReadStartTick = Environment.TickCount64;
            return true;
        }
    }

    private string? ReadOnWorker(Func<string?> reader, bool ownsLock, CancellationToken cancellation)
    {
        try
        {
            if (cancellation.IsCancellationRequested)
                return null;

            // 线程池使用 MTA，UIA 对象只在该线程内创建和访问。
            var text = reader()?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception)
        {
            // 不支持 TextPattern、元素失效或目标程序拒绝访问时由调用方回退。
            return null;
        }
        finally
        {
            lock (_stuckLock)
                _inFlightCount = Math.Max(0, _inFlightCount - 1);

            if (ownsLock)
                _readLock.Release();
        }
    }

    private static string? ReadFocusedSelection()
    {
        var automation = (IUIAutomation)new CUIAutomation();
        return ReadSelection(automation, automation.GetFocusedElement());
    }

    private static string? ReadSelectionWithRetry(int x, int y, CancellationToken cancellation)
    {
        var automation = (IUIAutomation)new CUIAutomation();
        var text = ReadFocusedOrPointSelection(automation, x, y);
        if (!string.IsNullOrWhiteSpace(text) || cancellation.IsCancellationRequested)
            return text;

        // Chromium / Electron 渲染进程可能在 WM_LBUTTONUP 后几十毫秒才将选区提交给 UIA 树。
        Thread.Sleep(RetryDelayMs);
        if (cancellation.IsCancellationRequested)
            return null;

        return ReadFocusedOrPointSelection(automation, x, y);
    }

    private static string? ReadFocusedOrPointSelection(IUIAutomation automation, int x, int y)
    {
        var focused = TryGetFocusedElement(automation);
        var focusedText = ReadSelectionUpwards(automation, focused);
        if (!string.IsNullOrWhiteSpace(focusedText))
            return focusedText;

        var pointElement = TryGetElementFromPoint(automation, x, y);
        var pointText = ReadSelectionUpwards(automation, pointElement);
        if (!string.IsNullOrWhiteSpace(pointText))
            return pointText;

        return ReadDocumentSelectionUnderWindow(automation, pointElement)
            ?? ReadDocumentSelectionUnderWindow(automation, focused);
    }

    private static IUIAutomationElement? TryGetFocusedElement(IUIAutomation automation)
    {
        try
        {
            return automation.GetFocusedElement();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IUIAutomationElement? TryGetElementFromPoint(IUIAutomation automation, int x, int y)
    {
        try
        {
            return automation.ElementFromPoint(new Point(x, y));
        }
        catch (Exception)
        {
            return null;
        }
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
        return source == null ? null : TryReadTextPatternSelection(source);
    }

    private static string? ReadSelectionUpwards(IUIAutomation automation, IUIAutomationElement? element)
    {
        if (element == null || IsPasswordSafe(element))
            return null;

        return FindFirstNonEmptySelection(
            element,
            current => GetParentElementSafe(automation, current),
            TryReadTextPatternSelection,
            MaxAncestorDepth);
    }

    private static string? ReadDocumentSelectionUnderWindow(IUIAutomation automation, IUIAutomationElement? element)
    {
        if (element == null)
            return null;

        try
        {
            var window = FindTopLevelWindow(automation, element);
            if (window == null)
                return null;

            var docCondition = automation.CreatePropertyCondition(
                UIA_PROPERTY_ID.UIA_ControlTypePropertyId,
                (int)UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId);
            var docs = window.FindAll(TreeScope.TreeScope_Descendants, docCondition);
            if (docs == null)
                return null;

            var count = Math.Min(docs.Length, MaxDocumentProbeCount);
            for (var i = 0; i < count; i++)
            {
                var docText = TryReadTextPatternSelection(docs.GetElement(i));
                if (!string.IsNullOrWhiteSpace(docText))
                    return docText;
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    private static IUIAutomationElement? FindTopLevelWindow(IUIAutomation automation, IUIAutomationElement element)
    {
        var root = automation.GetRootElement();
        IUIAutomationElement? candidate = null;
        var visited = 0;
        for (var current = element; current != null && visited < 32; current = GetParentElementSafe(automation, current))
        {
            visited++;
            try
            {
                if (automation.CompareElements(current, root))
                    break;

                if (current.CurrentControlType == UIA_CONTROLTYPE_ID.UIA_WindowControlTypeId)
                    candidate = current;
            }
            catch (Exception)
            {
                break;
            }
        }

        return candidate;
    }

    private static string? TryReadTextPatternSelection(IUIAutomationElement? element)
    {
        try
        {
            if (element == null || IsPasswordSafe(element))
                return null;

            if (element.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_IsTextPatternAvailablePropertyId) is not true)
                return null;

            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_TextPatternId) is not IUIAutomationTextPattern pattern)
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

            return text.Length == 0 || string.IsNullOrWhiteSpace(text.ToString()) ? null : text.ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsPasswordSafe(IUIAutomationElement element)
    {
        try
        {
            return element.CurrentIsPassword;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static IUIAutomationElement? GetParentElementSafe(IUIAutomation automation, IUIAutomationElement element)
    {
        try
        {
            return automation.ControlViewWalker.GetParentElement(element);
        }
        catch (Exception)
        {
            return null;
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
        for (var current = element; current != null; current = getParent(current))
        {
            if (hasTextPattern(current))
                return current;

            if (hasOwnSelection(current))
                return null;
        }

        return null;
    }

    /// <summary>
    /// 向上查找首个能返回非空选区的节点，避免停在自带空选区的子文本节点上。
    /// </summary>
    internal static string? FindFirstNonEmptySelection<T>(
        T? element, Func<T, T?> getParent, Func<T, string?> readSelection, int maxDepth = MaxAncestorDepth)
        where T : class
    {
        var visited = 0;
        for (var current = element; current != null && visited < maxDepth; current = getParent(current))
        {
            visited++;
            var text = readSelection(current);
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        return null;
    }
}
