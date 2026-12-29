using STranslate.Helpers;
using System.Drawing;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Windows.Win32;

using DrawingPoint = System.Drawing.Point;

namespace STranslate.Views;

/// <summary>
/// 显示在鼠标划词位置附近的无激活翻译入口。
/// </summary>
public partial class MouseSelectionIconWindow : Window
{
    private const int IconOffset = 10;
    private static readonly TimeSpan SourceCheckInterval = TimeSpan.FromMilliseconds(100);
    private const double InitialIconScale = 0.86;
    private static readonly Duration ShowAnimationDuration = TimeSpan.FromMilliseconds(140);
    private readonly DispatcherTimer _hideTimer;
    private int _showRequestId;
    private bool _clickReady;
    private readonly DispatcherTimer _sourceTimer;
    internal long SelectionId { get; private set; }
    internal event EventHandler<long>? Dismissed;
    internal Func<long, bool>? IsSelectionCurrent { get; set; }
    private readonly System.Windows.Size _designSize;
    private bool IsStale => SelectionId != 0 && IsSelectionCurrent?.Invoke(SelectionId) == false;

    /// <summary>
    /// 用户点击翻译图标时触发。
    /// </summary>
    public event EventHandler? TranslateRequested;

    /// <summary>
    /// 初始化鼠标划词悬浮图标窗口。
    /// </summary>
    public MouseSelectionIconWindow()
    {
        InitializeComponent();
        TranslateBtn.Focusable = false;
        // 跨屏后 WPF 会按新旧 DPI 换算并回写窗口宽高。始终从 XAML 的逻辑尺寸开始。
        _designSize = new System.Windows.Size(Width, Height);

        _hideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _hideTimer.Tick += (_, _) => HideWindow();

        _sourceTimer = new DispatcherTimer { Interval = SourceCheckInterval };
        _sourceTimer.Tick += (_, _) =>
        {
            if (IsStale)
                HideWindow();
        };

        MouseEnter += (_, _) => _hideTimer.Stop();
        MouseLeave += (_, _) => RestartHideTimer();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Win32Helper.DisableWindowActivation(this);
        Win32Helper.AddWndProcHook(this, KeepSourceActive);
    }

    // 同进程窗口仍可能在鼠标按下前请求激活。保留点击消息，让按钮正常完成来源校验。
    private static nint KeepSourceActive(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
        if (message != WM_MOUSEACTIVATE) return 0;
        handled = true;
        return MA_NOACTIVATE;
    }

    /// <summary>
    /// 仅显示图标，不传递文本
    /// </summary>
    /// <param name="point">鼠标的物理屏幕坐标</param>
    public void ShowAt(System.Windows.Point point) => ShowAt(point, 0);

    internal void ShowAt(System.Windows.Point point, long selectionId)
    {
        _clickReady = false;
        SelectionId = selectionId;
        var physicalPoint = new DrawingPoint((int)Math.Round(point.X), (int)Math.Round(point.Y));
        var monitor = MonitorInfo.GetDisplayMonitors()
            .FirstOrDefault(item => physicalPoint.X >= item.Bounds.Left && physicalPoint.X < item.Bounds.Right &&
                                    physicalPoint.Y >= item.Bounds.Top && physicalPoint.Y < item.Bounds.Bottom) ?? MonitorInfo.GetCursorDisplayMonitor();
        var dpi = Win32Helper.GetDpiScaleForPhysicalPoint(physicalPoint.X, physicalPoint.Y);
        var physicalWidth = Math.Max(1, (int)Math.Round(_designSize.Width * dpi.DpiScaleX));
        var physicalHeight = Math.Max(1, (int)Math.Round(_designSize.Height * dpi.DpiScaleY));
        var offsetX = (int)Math.Round(IconOffset * dpi.DpiScaleX);
        var offsetY = (int)Math.Round(IconOffset * dpi.DpiScaleY);
        var workArea = new Rectangle(
            (int)Math.Round(monitor.WorkingArea.Left),
            (int)Math.Round(monitor.WorkingArea.Top),
            (int)Math.Round(monitor.WorkingArea.Width),
            (int)Math.Round(monitor.WorkingArea.Height));

        var left = physicalPoint.X + offsetX;
        var top = physicalPoint.Y + offsetY;
        if (left + physicalWidth > workArea.Right)
            left = physicalPoint.X - physicalWidth - offsetX;
        if (top + physicalHeight > workArea.Bottom)
            top = physicalPoint.Y - physicalHeight - offsetY;

        left = Math.Clamp(left, workArea.Left, workArea.Right - physicalWidth);
        top = Math.Clamp(top, workArea.Top, workArea.Bottom - physicalHeight);

        var showRequestId = ++_showRequestId;
        StopShowAnimation();
        PrepareContentForShow();
        Win32Helper.SetWindowCloaked(this, cloaked: true);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Win32Helper.SetWindowPhysicalBounds(this, left, top, physicalWidth, physicalHeight, showWindow: false);
        Show();
        if (selectionId != 0 && IsSelectionCurrent != null) _sourceTimer.Start();
        else _sourceTimer.Stop();
        RestartHideTimer();
        // Render 优先级本身不保证画面已经提交；Loaded 可确保透明初始帧先完成布局和渲染。
        _ = Dispatcher.InvokeAsync(
            () =>
            {
                if (showRequestId != _showRequestId || !IsVisible)
                    return;
                if (IsStale)
                {
                    HideWindow();
                    return;
                }
                // 第一次定位可能同步触发 WM_DPICHANGED；目标屏完成布局后校准一次。
                Width = _designSize.Width;
                Height = _designSize.Height;
                UpdateLayout();
                Win32Helper.SetWindowPhysicalBounds(this, left, top, physicalWidth, physicalHeight, showWindow: false);
                RevealAndAnimate(showRequestId);
            },
            DispatcherPriority.Loaded);
    }

    internal void StartShowAnimation()
    {
        var showRequestId = _showRequestId;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var opacityAnimation = CreateShowAnimation(0, 1, easing);
        opacityAnimation.Completed += (_, _) =>
        {
            if (showRequestId == _showRequestId && IsVisible)
            {
                // 先在动画仍保持终值时更新基值，再移除时钟，避免完成瞬间跳回透明初始态。
                IconRoot.Opacity = 1;
                IconScaleTransform.ScaleX = 1;
                IconScaleTransform.ScaleY = 1;
                StopShowAnimation();
            }
        };

        IconRoot.BeginAnimation(
            OpacityProperty,
            opacityAnimation,
            HandoffBehavior.SnapshotAndReplace);
        IconScaleTransform.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            CreateShowAnimation(InitialIconScale, 1, easing),
            HandoffBehavior.SnapshotAndReplace);
        IconScaleTransform.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            CreateShowAnimation(InitialIconScale, 1, easing),
            HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// 隐藏当前悬浮图标。
    /// </summary>
    public void HideWindow() => HideWindow(dismiss: true);

    private void HideWindow(bool dismiss)
    {
        _clickReady = false;
        _showRequestId++;
        _sourceTimer.Stop();
        _hideTimer.Stop();
        if (!IsVisible)
            return;
        if (dismiss) Dismissed?.Invoke(this, SelectionId);

        Win32Helper.SetWindowCloaked(this, cloaked: true);
        StopShowAnimation();
        Hide();
    }

    /// <summary>
    /// 判断物理屏幕坐标是否位于当前图标窗口内。
    /// </summary>
    /// <param name="point">物理屏幕坐标。</param>
    /// <returns>窗口可见且坐标位于窗口内时返回 true。</returns>
    public bool ContainsPhysicalPoint(DrawingPoint point)
    {
        if (!IsVisible)
            return false;

        var hwnd = Win32Helper.GetWindowHandle(this);
        return PInvoke.GetWindowRect(hwnd, out var bounds) &&
               point.X >= bounds.left &&
               point.X < bounds.right &&
               point.Y >= bounds.top &&
               point.Y < bounds.bottom;
    }

    private void TranslateBtn_Click(object sender, RoutedEventArgs e)
    {
        // 只消费已完成显示的本次请求，隐藏、过期和重复派发的点击都不能取词。
        if (!IsVisible || !_clickReady) return;
        _clickReady = false;
        if (!(IsSelectionCurrent?.Invoke(SelectionId) ?? SelectionId == 0))
        {
            HideWindow();
            return;
        }
        HideWindow(dismiss: false);
        TranslateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RestartHideTimer()
    {
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void RevealAndAnimate(int showRequestId)
    {
        if (showRequestId != _showRequestId || !IsVisible)
            return;

        // 等 DWM 接收透明初始帧，并在 Cloak 内挂好动画时钟后再显示，避免暴露动画前后的中间基值。
        Win32Helper.FlushDesktopComposition();
        StartShowAnimation();
        Win32Helper.SetWindowCloaked(this, cloaked: false);
        _clickReady = true;
    }

    private void PrepareContentForShow()
    {
        IconRoot.Opacity = 0;
        IconScaleTransform.ScaleX = InitialIconScale;
        IconScaleTransform.ScaleY = InitialIconScale;
    }

    private void StopShowAnimation()
    {
        IconRoot.BeginAnimation(OpacityProperty, null);
        IconScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        IconScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    private static DoubleAnimation CreateShowAnimation(double from, double to, IEasingFunction easing)
        => new(from, to, ShowAnimationDuration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.HoldEnd
        };
}
