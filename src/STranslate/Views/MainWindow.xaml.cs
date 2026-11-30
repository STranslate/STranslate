using CommunityToolkit.Mvvm.DependencyInjection;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.ViewModels;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Threading;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STranslate.Views;

public partial class MainWindow : IDisposable
{
    private const int WmNcHitTest = 0x0084;

    private static readonly IntPtr HtClient = new(1);
    private static readonly IntPtr HtLeft = new(10);
    private static readonly IntPtr HtRight = new(11);

    private readonly MainWindowViewModel _viewModel;
    private readonly Settings _settings;
    private bool _disposed = false;
    private HwndSource? _hwndSource;
    private TopEdgeAutoHideController? _topEdgeAutoHide;
    private WindowShowAnimation? _showAnimation;
    private DispatcherOperation? _pendingHide;

    public bool IsTopEdgeDocked => _topEdgeAutoHide?.IsDocked == true;
    public bool IsTopEdgeCollapsed => _topEdgeAutoHide?.IsCollapsed == true;

    internal void PrepareHiddenLayout()
    {
        // 隐藏的 Window 默认是 Collapsed。直接测量内容才能提前创建控件模板。
        ApplyTemplate();
        if (Content is UIElement content)
        {
            var width = double.IsNaN(Width) ? MinWidth : Math.Max(MinWidth, Width);
            content.Measure(new Size(width, MaxHeight));
        }
    }

    public bool ExpandFromTopEdge()
    {
        if (IsTopEdgeDocked) StopShowAnimation();
        return _topEdgeAutoHide?.Expand() == true;
    }

    internal void PrepareShowAnimation()
    {
        StopShowAnimation();
        if (!IsVisible && !IsTopEdgeDocked && SystemParameters.ClientAreaAnimation)
            _showAnimation = WindowShowAnimation.TryCreate(this);
    }

    internal void StartShowAnimation(Action activate)
    {
        if (!IsVisible) return;
        if (_showAnimation?.IsActive != true)
        {
            activate();
            return;
        }

        var mode = WindowActivationContext.Current;
        var foreground = Win32Helper.GetForegroundWindow();
        var lastInput = Win32Helper.GetLastInputTime();
        _showAnimation.Start(() =>
        {
            // Explorer 关闭托盘浮层也会切换前台。只有出现新输入才视为用户切走。
            var current = Win32Helper.GetForegroundWindow();
            if (current != 0 && current != foreground && !Win32Helper.IsForegroundWindow(this) &&
                lastInput != Win32Helper.GetLastInputTime())
            {
                if (_settings.HideWhenDeactivated && !_viewModel.IsTopmost && !IsTopEdgeDocked)
                    _viewModel.Hide();
                return;
            }
            // 在首个可见帧沿用本次唤起的置前策略。
            using var scope = WindowActivationContext.Push(mode);
            activate();
        });
    }

    internal void HideToTray()
    {
        Hide();
        _topEdgeAutoHide?.Undock(restoreWindow: false);
    }

    private void StopShowAnimation()
    {
        _pendingHide?.Abort();
        _pendingHide = null;
        var animation = _showAnimation;
        _showAnimation = null;
        animation?.Dispose();
    }

    private void FocusInputAfterTopEdgeExpand()
    {
        if (!_viewModel.IsInputBoxVisible || !IsVisible)
            return;

        // 感应条展开不主动激活外部应用，但主窗口内部应恢复到输入框。
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && _viewModel.IsInputBoxVisible)
            {
                PART_Input.Focus();
                Keyboard.Focus(PART_Input);
            }
        }, DispatcherPriority.Input);
    }

    public MainWindow()
    {
        _viewModel = Ioc.Default.GetRequiredService<MainWindowViewModel>();
        _settings = Ioc.Default.GetRequiredService<Settings>();

        DataContext = _viewModel;

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) StopShowAnimation();
        };

        InitializeComponent();

        //Notification.Show("STranslate", "Welcome to STranslate!");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 首次显示前也要接收 Explorer 重建托盘的通知。
        _hwndSource = Win32Helper.AddWndProcHook(this, WndProc);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 等现代窗口模板安装完 WindowChrome 后再挂接，确保本钩子优先处理样式变更。
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = Win32Helper.AddWndProcHook(this, WndProc);
        Win32Helper.DisableMaximize(this);
        _topEdgeAutoHide ??= new TopEdgeAutoHideController(this, () => _settings.AutoHideAtTopEdge,
            FocusInputAfterTopEdgeExpand, () => _settings.TopEdgeAutoHideDelayMs,
            () => _showAnimation?.IsActive == true);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!IsVisible || _showAnimation?.IsWaitingForReveal == true || _pendingHide != null)
            return;

        // WM_ACTIVATE 交接时前台句柄可能仍是旧值。在当前消息结束后确认失焦，
        // 期间新的显示请求会取消这次检查。
        _pendingHide = Dispatcher.InvokeAsync(() =>
        {
            _pendingHide = null;
            if (!IsVisible || IsActive || Win32Helper.IsForegroundWindow(this)) return;
            StopShowAnimation();
            _topEdgeAutoHide?.Update();
            if (_settings.HideWhenDeactivated && !_viewModel.IsTopmost && !IsTopEdgeDocked)
                _viewModel.Hide();
        }, DispatcherPriority.Input);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || Application.Current is not App { IsShutdownRequested: false }) return;

        // WPF 在 Closing 返回后才允许隐藏窗口。系统关闭和失焦都可以被后续唤起取消。
        e.Cancel = true;
        _pendingHide?.Abort();
        _pendingHide = Dispatcher.InvokeAsync(() =>
        {
            _pendingHide = null;
            _viewModel.Hide();
        }, DispatcherPriority.Send);
    }

    private void OnClosed(object sender, EventArgs e)
    {
        StopShowAnimation();
        _topEdgeAutoHide?.Dispose();
        _topEdgeAutoHide = null;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0231) _topEdgeAutoHide?.SetMoving(true); // WM_ENTERSIZEMOVE
        if (msg == 0x0232) _topEdgeAutoHide?.SetMoving(false); // WM_EXITSIZEMOVE
        // 隐藏标题栏按钮不会禁止系统最大化，统一拦截双击、拖拽和快捷键等入口。
        if (Win32Helper.HandleMaximizeMessage(msg, wParam, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == Win32Helper.TaskbarCreatedMessage)
        {
            Dispatcher.BeginInvoke(RefreshNotifyIcon, DispatcherPriority.Loaded);
        }

        if (msg == WmNcHitTest && TryHandleHorizontalResizeHitTest(lParam, out var hitTestResult))
        {
            handled = true;
            return hitTestResult;
        }

        return IntPtr.Zero;
    }

    private bool TryHandleHorizontalResizeHitTest(IntPtr lParam, out IntPtr hitTestResult)
    {
        hitTestResult = IntPtr.Zero;

        var hwnd = Win32Helper.GetWindowHandle(this);
        if (!PInvoke.GetWindowRect(hwnd, out var windowRect))
            return false;

        var cursorX = GetSignedLowWord(lParam);
        var cursorY = GetSignedHighWord(lParam);
        var resizeBorder = GetResizeBorderThickness();

        var isLeftBorder = cursorX >= windowRect.left && cursorX < windowRect.left + resizeBorder.Width;
        var isRightBorder = cursorX <= windowRect.right && cursorX > windowRect.right - resizeBorder.Width;
        if (isLeftBorder)
        {
            hitTestResult = HtLeft;
            return true;
        }

        if (isRightBorder)
        {
            hitTestResult = HtRight;
            return true;
        }

        var isTopBorder = cursorY >= windowRect.top && cursorY < windowRect.top + resizeBorder.Height;
        var isBottomBorder = cursorY <= windowRect.bottom && cursorY > windowRect.bottom - resizeBorder.Height;
        if (isTopBorder || isBottomBorder)
        {
            // 高度交给 SizeToContent 跟随内容变化，边缘命中退回 client 可阻止手动纵向 resize。
            hitTestResult = HtClient;
            return true;
        }

        return false;
    }

    private static Size GetResizeBorderThickness()
    {
        var paddedBorder = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXPADDEDBORDER);
        var width = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSIZEFRAME) + paddedBorder;
        var height = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYSIZEFRAME) + paddedBorder;

        return new Size(Math.Max(1, width), Math.Max(1, height));
    }

    private static int GetSignedLowWord(IntPtr value) => unchecked((short)((long)value & 0xffff));

    private static int GetSignedHighWord(IntPtr value) => unchecked((short)(((long)value >> 16) & 0xffff));

    private void RefreshNotifyIcon()
    {
        var shouldHide = _settings.HideNotifyIcon;

        // 如果配置显示托盘图标，则不需要刷新
        if (!shouldHide) return;

        _settings.HideNotifyIcon = false;
        _settings.HideNotifyIcon = shouldHide;
    }

    #region IDisposable

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                StopShowAnimation();
                _topEdgeAutoHide?.Dispose();
                _topEdgeAutoHide = null;
                _hwndSource?.Dispose();
                PART_NotifyIcon.Dispose();
            }

            _disposed = true;
        }
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    #endregion
}
