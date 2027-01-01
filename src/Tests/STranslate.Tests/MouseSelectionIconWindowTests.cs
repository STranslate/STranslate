using STranslate.Views;
using STranslate.Helpers;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class MouseSelectionIconWindowTests
{
    [Fact]
    public void IconContentStartsHiddenWhileWindowRemainsOpaque()
    {
        WpfUiCollection.Run(() =>
        {
            var window = new MouseSelectionIconWindow();
            Assert.Equal(1d, window.Opacity);
            Assert.Equal(0d, window.IconRoot.Opacity);
        });
    }

    [Fact]
    public void ShowAnimationTargetsIconContentInsteadOfWindow()
    {
        WpfUiCollection.Run(() =>
        {
            var window = new MouseSelectionIconWindow();
            window.StartShowAnimation();

            Assert.False(window.HasAnimatedProperties);
            Assert.True(window.IconRoot.HasAnimatedProperties);
            Assert.Equal(0d, window.IconRoot.GetAnimationBaseValue(UIElement.OpacityProperty));
        });
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [Fact]
    public void MouseActivationKeepsOriginalFocusAndClickStillChecksSelection()
    {
        MouseSelectionIconWindow window = null!;
        var point = new Point(120, 120);
        var requests = new List<long>();
        long current = 0;
        void Click() => window.TranslateBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        void ShowAndCheck(long id, Action check)
        {
            WpfUiCollection.Run(() =>
            {
                current = id;
                window.ShowAt(point, id);
            });
            window.Dispatcher.Invoke(() =>
            {
                Assert.True(window.IsLoaded);
                Assert.True(window.IsVisible);
                Assert.False(window.IsActive);
                Assert.Equal(id, window.SelectionId);
                check();
            }, DispatcherPriority.ApplicationIdle);
        }

        try
        {
            WpfUiCollection.Run(() =>
            {
                window = new MouseSelectionIconWindow { Opacity = 0, ShowActivated = false };
                var handle = new WindowInteropHelper(window).EnsureHandle();
                Assert.NotEqual(0, handle);
                // 向真实窗口发送客户区按下对应的 WM_MOUSEACTIVATE，不向桌面注入鼠标事件。
                const uint mouseActivate = 0x0021;
                const int noActivate = 3;
                const int clientLeftDown = ((int)Windows.Win32.PInvoke.WM_LBUTTONDOWN << 16) | 1;
                Assert.Equal((nint)noActivate, SendMessage(handle, mouseActivate, handle, clientLeftDown));
                Assert.False(window.TranslateBtn.Focusable);
                var style = Windows.Win32.PInvoke.GetWindowLongPtr(Win32Helper.GetWindowHandle(window),
                    Windows.Win32.UI.WindowsAndMessaging.WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
                Assert.NotEqual(0, style & (nint)Windows.Win32.UI.WindowsAndMessaging.WINDOW_EX_STYLE.WS_EX_NOACTIVATE);

                window.TranslateRequested += (_, _) => requests.Add(window.SelectionId);
                window.IsSelectionCurrent = id => id == current;
                Click(); // 仅创建句柄，尚未显示。
                Assert.Empty(requests);
            });

            ShowAndCheck(41, () =>
            {
                current = 42; // 已显示的选区失效。
                Click();
                Assert.Empty(requests);
                Assert.False(window.IsVisible);
            });
            ShowAndCheck(42, () =>
            {
                window.HideWindow();
                Click(); // 来源仍有效，但窗口已隐藏。
                Assert.Empty(requests);
            });
            ShowAndCheck(43, () =>
            {
                Click();
                Assert.Equal([43L], requests);
                Assert.False(window.IsVisible);
                Click();
                Assert.Equal([43L], requests);
            });
        }
        finally { WpfUiCollection.Run(() => window?.Close()); }
    }

    [Fact]
    public void RepeatedShowKeepsDesignSizeOnEveryMonitor()
    {
        MouseSelectionIconWindow? icon = null;
        try
        {
            WpfUiCollection.Run(() => icon = new MouseSelectionIconWindow { Opacity = 0 });
            var screens = MonitorInfo.GetDisplayMonitors();
            Assert.NotEmpty(screens);
            for (int round = 0; round < 3; round++)
            foreach (var screen in screens)
            {
                var x = (int)screen.WorkingArea.Left + 120;
                var y = (int)screen.WorkingArea.Top + 120;
                WpfUiCollection.Run(() =>
                {
                    // 模拟跨屏后 WPF 将原生窗口尺寸回写到 Width / Height。
                    icon!.Width = icon.Height = 8;
                    icon.ShowAt(new Point(x, y));
                });
                icon!.Dispatcher.Invoke(() =>
                {
                    var dpi = Win32Helper.GetDpiScaleForPhysicalPoint(x, y);
                    Assert.InRange(icon.ActualWidth, 39, 41);
                    Assert.InRange(icon.ActualHeight, 39, 41);
                    Assert.True(icon.ContainsPhysicalPoint(new System.Drawing.Point(
                        x + (int)(30 * dpi.DpiScaleX), y + (int)(30 * dpi.DpiScaleY))));
                    icon.HideWindow();
                }, DispatcherPriority.ApplicationIdle);
            }
        }
        finally
        {
            WpfUiCollection.Run(() => icon?.Close());
        }
    }
}
