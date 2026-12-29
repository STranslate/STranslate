using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STranslate.Services;

/// <summary>
/// 在专用消息线程中监听全局鼠标选词手势。
/// </summary>
/// <param name="logger">日志记录器。</param>
public sealed class MouseHookService(ILogger<MouseHookService> logger) : IMouseHookService
{
    private static readonly TimeSpan ThreadTransitionTimeout = TimeSpan.FromSeconds(2);
    private readonly Lock _stateLock = new();
    private readonly Lock _eventDispatchLock = new();
    private Task _eventDispatchTask = Task.CompletedTask;
    private Thread? _hookThread;
    private TaskCompletionSource? _startupCompleted;
    private bool _stopping;
    private UnhookWindowsHookExSafeHandle? _hookHandle;
    private HOOKPROC? _hookProc;
    private MouseSelectionGestureDetector? _gestureDetector;
    private HCURSOR _iBeamCursor;
    private uint _hookThreadId;
    private bool _startupSucceeded;
    private MouseOrigin _origin;
    private bool _hasPreviewGesture;
    private long _pressedAt;
    private volatile nint _iconWindow;
    private volatile bool _shouldRun;
    private readonly Lock _lifecycle = new();
    private int _restartVersion;
    private bool _systemEventsSubscribed;
    private volatile bool _disposed;
    public event Action? StartupRetryRequested;
    bool IMouseHookService.IsRequested => _shouldRun;

    public nint IconWindow { get => _iconWindow; set => _iconWindow = value; }

    /// <summary>
    /// 鼠标左键开始操作时触发，用于清理上一次未完成的交互。
    /// </summary>
    public event EventHandler<Point>? SelectionStarted;
    public event EventHandler? PreviewCanceled;

    /// <summary>
    /// 检测到可能的文本选中操作时触发。
    /// </summary>
    public event EventHandler<MouseSelectionCompletedEventArgs>? SelectionCompleted;

    /// <summary>
    /// 获取 Hook 线程是否正在运行。
    /// </summary>
    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _hookThread is { IsAlive: true } && !_stopping && _startupSucceeded;
        }
    }

    /// <summary>
    /// 启动全局鼠标监听。
    /// </summary>
    /// <returns>Hook 是否成功安装。</returns>
    public bool Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 重建期间的额外启动只复用当前请求。暂时不可用时也不能撤销原有监听或作废恢复任务。
            if (_shouldRun) return StartCore(Volatile.Read(ref _restartVersion));
            _shouldRun = true;
            Interlocked.Increment(ref _restartVersion);
            SubscribeSystemEvents();
            if (StartCore()) return true;
            _shouldRun = false;
            return false;
        }
    }

    private bool StartCore(int? recoveryVersion = null)
    {
        TaskCompletionSource startupCompleted;

        lock (_stateLock)
        {
            if (_disposed || !_shouldRun || !IsCurrentRecovery(recoveryVersion)) return false;
            if (_hookThread is { IsAlive: true })
            {
                if (_stopping) return false;
                startupCompleted = _startupCompleted!;
            }
            else
            {
                _startupSucceeded = false;
                _stopping = false;
                startupCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _startupCompleted = startupCompleted;
                _hookThread = new Thread(RunHookThread)
                {
                    IsBackground = true,
                    Name = "STranslate.MouseHook"
                };
                _hookThread.Start();
            }
        }

        if (!startupCompleted.Task.Wait(ThreadTransitionTimeout))
        {
            logger.LogError("Timed out while starting the global mouse hook thread.");
            StopHookCore(recoveryVersion);
            return false;
        }

        lock (_stateLock)
            return startupCompleted == _startupCompleted && !_stopping && _startupSucceeded;
    }

    /// <summary>
    /// 停止全局鼠标监听。
    /// </summary>
    public void Stop()
    {
        lock (_lifecycle)
        {
            _shouldRun = false;
            Interlocked.Increment(ref _restartVersion);
            StopHookCore();
        }
    }

    private bool IsCurrentRecovery(int? version) =>
        version == null || version == Volatile.Read(ref _restartVersion);

    private void StopHookCore(int? recoveryVersion = null)
    {
        Thread? hookThread;
        lock (_stateLock)
        {
            if (!IsCurrentRecovery(recoveryVersion)) return;
            hookThread = _hookThread;
            _stopping = true;
            if (hookThread is null) return;

            // 在线程标识仍受保护时投递退出消息，等待线程退出时不占用锁。
            if (_hookThreadId != 0)
                PInvoke.PostThreadMessage(_hookThreadId, PInvoke.WM_QUIT, default, default);
        }

        if (hookThread != Thread.CurrentThread && !hookThread.Join(ThreadTransitionTimeout))
            logger.LogWarning("Timed out while stopping the global mouse hook thread.");

        lock (_stateLock)
        {
            if (_hookThread == hookThread && !hookThread.IsAlive)
            {
                _hookThread = null;
                _hookThreadId = 0;
                _startupSucceeded = false;
            }
        }
    }

    private void RunHookThread()
    {
        try
        {
            PInvoke.PeekMessage(out _, HWND.Null, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_NOREMOVE);
            lock (_stateLock)
            {
                if (_stopping || _disposed || !_shouldRun) return;
                _hookThreadId = PInvoke.GetCurrentThreadId();
            }

            var horizontalThreshold = Math.Max(1, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXDRAG));
            var verticalThreshold = Math.Max(1, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYDRAG));
            var doubleClickWidth = Math.Max(1, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXDOUBLECLK));
            var doubleClickHeight = Math.Max(1, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYDOUBLECLK));
            _gestureDetector = new MouseSelectionGestureDetector(
                horizontalThreshold,
                verticalThreshold,
                doubleClickWidth,
                doubleClickHeight,
                PInvoke.GetDoubleClickTime());
            _iBeamCursor = PInvoke.LoadCursor(HINSTANCE.Null, PInvoke.IDC_IBEAM);
            _hookProc = HookCallback;

            using var process = Process.GetCurrentProcess();
            using var module = process.MainModule;
            var moduleHandle = PInvoke.GetModuleHandle(module?.ModuleName);
            _hookHandle = PInvoke.SetWindowsHookEx(
                WINDOWS_HOOK_ID.WH_MOUSE_LL,
                _hookProc,
                moduleHandle,
                0);

            if (_hookHandle.IsInvalid)
            {
                logger.LogError("Failed to install global mouse hook. Error code: {ErrorCode}", Marshal.GetLastWin32Error());
                return;
            }

            lock (_stateLock)
            {
                if (_stopping || _disposed || !_shouldRun) return;
                _startupSucceeded = true;
                _startupCompleted?.TrySetResult();
            }
            logger.LogInformation("Global mouse hook started on dedicated thread {ThreadId}.", _hookThreadId);
            while (PInvoke.GetMessage(out var message, HWND.Null, 0, 0).Value > 0)
            {
                PInvoke.TranslateMessage(message);
                PInvoke.DispatchMessage(message);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Global mouse hook thread crashed.");
        }
        finally
        {
            _hookHandle?.Dispose();
            _hookHandle = null;
            _hookProc = null;
            _gestureDetector = null;
            _iBeamCursor = HCURSOR.Null;

            lock (_stateLock)
            {
                _startupSucceeded = false;
                _hookThreadId = 0;
                _startupCompleted?.TrySetResult();
            }

            logger.LogInformation("Global mouse hook stopped.");
        }
    }

    private LRESULT HookCallback(int nCode, WPARAM wParam, LPARAM lParam)
    {
        if (nCode < 0 || _gestureDetector is null)
            return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);

        var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        var point = new Point(data.pt.X, data.pt.Y);
        var message = (uint)wParam.Value;

        if (message == PInvoke.WM_LBUTTONDOWN)
        {
            _pressedAt = Stopwatch.GetTimestamp();
            _origin = MouseOrigin.Capture(point);
            if (_origin.Window != 0 && _origin.Window == IconWindow)
            {
                _gestureDetector.Reset();
                return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);
            }
            _hasPreviewGesture = false;
            _gestureDetector.OnLeftButtonDown(point, data.time, IsIBeamCursor());
            QueueEvent(() => SelectionStarted?.Invoke(this, point));
        }
        else if (message == PInvoke.WM_MOUSEWHEEL || message == PInvoke.WM_MOUSEHWHEEL || message == PInvoke.WM_RBUTTONDOWN)
        {
            // 只对一次有效手势的首次滚动/右键清理预览，避免滚动时逐帧安排 UI 工作。
            if (!_gestureDetector.IsTracking)
            {
                _gestureDetector.Reset();
                if (_hasPreviewGesture)
                {
                    _hasPreviewGesture = false;
                    QueueEvent(() => PreviewCanceled?.Invoke(this, EventArgs.Empty));
                }
            }
        }
        else if (message == PInvoke.WM_MOUSEMOVE)
        {
            if (_gestureDetector.IsTracking)
                _gestureDetector.OnMouseMove(point, IsIBeamCursor());
        }
        else if (message == PInvoke.WM_LBUTTONUP &&
                 _gestureDetector.TryComplete(point, IsIBeamCursor(), out var completedPoint, out var hasIBeam))
        {
            _hasPreviewGesture = true;
            var origin = _origin;
            var pressedAt = _pressedAt;
            // 非标准光标双击以触发选词的第二次按下为准，松手的轻微抖动可能已经落在字形外。
            var anchor = _gestureDetector.CompletedDoubleClick && !hasIBeam ? origin.Down : completedPoint;
            var down = _gestureDetector.CompletedDoubleClick ? anchor : origin.Down;
            var released = Environment.TickCount64;
            QueueEvent(() => SelectionCompleted?.Invoke(this, new(anchor, hasIBeam)
            {
                DownPoint = down, Window = origin.Window, ReleasedAt = released, PressedAt = pressedAt,
                Blocked = !origin.StillValid(completedPoint, hasIBeam)
            }));
        }

        return PInvoke.CallNextHookEx(HHOOK.Null, nCode, wParam, lParam);
    }

    private bool IsIBeamCursor()
    {
        var cursorInfo = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
        return PInvoke.GetCursorInfo(ref cursorInfo) && cursorInfo.hCursor == _iBeamCursor;
    }

    private void QueueEvent(Action callback)
    {
        lock (_eventDispatchLock)
        {
            // Hook 回调不能等待业务逻辑；串行续接可在立即返回的同时保持按下/抬起事件顺序。
            var source = _startupCompleted;
            _eventDispatchTask = _eventDispatchTask.ContinueWith(
                _ =>
                {
                    lock (_stateLock)
                        if (source != _startupCompleted || _stopping || !_startupSucceeded) return;
                    InvokeEventHandler(callback);
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private void InvokeEventHandler(Action callback)
    {
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled error in global mouse hook event handler.");
        }
    }

    private void SubscribeSystemEvents()
    {
        if (_systemEventsSubscribed)
            return;

        _systemEventsSubscribed = true;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    private void UnsubscribeSystemEvents()
    {
        if (!_systemEventsSubscribed)
            return;

        _systemEventsSubscribed = false;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            ScheduleHookRestart("PowerResume");
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
            ScheduleHookRestart("SessionUnlock");
    }

    private void ScheduleHookRestart(string reason)
    {
        // 系统事件线程只登记新版本，不等待上一次重建或线程退出。
        if (_disposed) return;
        var version = Interlocked.Increment(ref _restartVersion);

        _ = Task.Run(async () =>
        {
            using var activity = App.BeginActivity();
            try
            {
                foreach (var delay in new[] { 1000, 2000, 5000 })
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (_disposed || !IsCurrentRecovery(version) || App.Current?.Dispatcher.HasShutdownStarted == true)
                        return;
                    if (!_shouldRun)
                    {
                        // 仅当协调服务仍有未成功的用户请求时，才会再次尝试安装。
                        StartupRetryRequested?.Invoke();
                        return;
                    }
                    // 仅在改变线程状态的短临界区核对版本，等待退出和启动时不占用生命周期锁。
                    StopHookCore(version);
                    if (StartCore(version) || !IsCurrentRecovery(version)) return;
                }
                logger.LogWarning("Could not refresh the mouse hook after {Reason}.", reason);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to refresh global mouse hook after {Reason}.", reason);
            }
        });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            _shouldRun = false;
            Interlocked.Increment(ref _restartVersion);
            UnsubscribeSystemEvents();
            StopHookCore();
        }
        try
        {
            _eventDispatchTask.Wait(ThreadTransitionTimeout);
        }
        catch (AggregateException ex)
        {
            logger.LogDebug(ex, "Ignored error while draining global mouse hook events.");
        }
    }
}

/// <summary>
/// 描述一次全局鼠标文本选中操作。
/// </summary>
/// <param name="ScreenPoint">选中操作完成时的物理屏幕坐标。</param>
/// <param name="HasIBeam">本次手势期间是否检测到系统标准工字光标。</param>
public sealed record MouseSelectionCompletedEventArgs(Point ScreenPoint)
{
    public MouseSelectionCompletedEventArgs(Point ScreenPoint, bool HasIBeam) : this(ScreenPoint)
        => this.HasIBeam = HasIBeam;

    public bool HasIBeam { get; init; } = true;
    internal Point DownPoint { get; init; } = ScreenPoint;
    internal nint Window { get; init; }
    internal bool Blocked { get; init; }
    internal long ReleasedAt { get; init; } = Environment.TickCount64;
    internal long PressedAt { get; init; } = Stopwatch.GetTimestamp();
}

/// <summary>按下时只记录原生窗口几何信息；不在 Hook 中调用 UIA 或等待其他进程响应。</summary>
internal readonly record struct MouseOrigin(Point Down, nint Window, RECT Bounds, bool Client)
{
    internal static MouseOrigin Capture(Point point)
    {
        var hwnd = PInvoke.GetAncestor(PInvoke.WindowFromPoint(point), GET_ANCESTOR_FLAGS.GA_ROOT);
        if (hwnd == HWND.Null || !PInvoke.GetWindowRect(hwnd, out var bounds)) return default;
        var local = point;
        var client = PInvoke.ScreenToClient(hwnd, ref local) && PInvoke.GetClientRect(hwnd, out var area) &&
                     local.X >= area.left && local.X < area.right && local.Y >= area.top && local.Y < area.bottom;
        return new(point, (nint)hwnd, bounds, client);
    }

    internal bool StillValid(Point up, bool hasIBeam)
    {
        if (!Client || Window == 0 || Window != Helpers.Win32Helper.GetForegroundWindow() ||
            Window == (nint)PInvoke.GetShellWindow() || Window == (nint)PInvoke.GetDesktopWindow()) return false;
        // 反向拖选允许在标题栏或窗口边缘松开。起点仍须在客户区内。
        if (hasIBeam) return true;
        var end = Capture(up);
        return end.Client && end.Window == Window && end.Bounds.Equals(Bounds);
    }
}

internal sealed class MouseSelectionGestureDetector(
    int horizontalThreshold,
    int verticalThreshold,
    int doubleClickWidth,
    int doubleClickHeight,
    uint doubleClickTime)
{
    private Point _startPoint;
    private uint _startTime;
    private Point _firstClickPoint;
    private uint _firstClickTime;
    private bool _isLeftButtonDown;
    private bool _isDragging;
    private bool _hasSeenIBeam;
    private bool _hasPendingClick;
    private bool _pendingClickHadIBeam;
    private bool _isPotentialSecondClick;

    internal bool IsTracking => _isLeftButtonDown;
    internal bool CompletedDoubleClick { get; private set; }

    internal void OnLeftButtonDown(Point point, uint timestamp, bool isIBeam)
    {
        _startPoint = point;
        _startTime = timestamp;
        _isLeftButtonDown = true;
        _isDragging = false;
        _hasSeenIBeam = isIBeam;
        _isPotentialSecondClick = IsWithinDoubleClickBounds(point, timestamp);
    }

    internal void OnMouseMove(Point point, bool isIBeam)
    {
        if (!_isLeftButtonDown)
            return;

        _hasSeenIBeam |= isIBeam;
        if (!_isDragging)
        {
            _isDragging = Math.Abs(point.X - _startPoint.X) >= horizontalThreshold ||
                          Math.Abs(point.Y - _startPoint.Y) >= verticalThreshold;
        }
    }

    internal bool TryComplete(Point point, bool isIBeam, out Point completedPoint) =>
        TryComplete(point, isIBeam, out completedPoint, out var hasIBeam) && hasIBeam;

    internal bool TryComplete(Point point, bool isIBeam, out Point completedPoint, out bool hasIBeam)
    {
        completedPoint = point;
        CompletedDoubleClick = false;
        hasIBeam = false;
        if (!_isLeftButtonDown)
            return false;

        // 极短的拖动可能没有独立的移动消息，以抬起点补齐最后一次采样。
        OnMouseMove(point, isIBeam);
        if (_isDragging)
        {
            if (point == _startPoint)
            {
                Reset();
                return false;
            }
            hasIBeam = _hasSeenIBeam;
            Reset();
            return true;
        }

        // 混合光标的两次单击不能消耗第二击。它可能是紧接着双击选词的第一击。
        if (_isPotentialSecondClick && _pendingClickHadIBeam == _hasSeenIBeam)
        {
            CompletedDoubleClick = true;
            hasIBeam = _hasSeenIBeam;
            Reset();
            return true;
        }

        StorePendingClick();
        return false;
    }

    private void StorePendingClick()
    {
        _isLeftButtonDown = false;
        _isDragging = false;
        _isPotentialSecondClick = false;
        _hasPendingClick = true;
        _pendingClickHadIBeam = _hasSeenIBeam;
        _hasSeenIBeam = false;
        _firstClickPoint = _startPoint;
        _firstClickTime = _startTime;
    }

    private bool IsWithinDoubleClickBounds(Point point, uint timestamp)
    {
        if (!_hasPendingClick || unchecked(timestamp - _firstClickTime) > doubleClickTime)
            return false;

        return Math.Abs(point.X - _firstClickPoint.X) * 2 <= doubleClickWidth &&
               Math.Abs(point.Y - _firstClickPoint.Y) * 2 <= doubleClickHeight;
    }

    internal void Reset()
    {
        _isLeftButtonDown = false;
        _isDragging = false;
        _hasSeenIBeam = false;
        _hasPendingClick = false;
        _pendingClickHadIBeam = false;
        _isPotentialSecondClick = false;
    }
}

/// <summary>
/// 定义全局鼠标拖动监听的生命周期与事件。
/// </summary>
public interface IMouseHookService : IDisposable
{
    nint IconWindow { get => 0; set { } }

    /// <summary>滚动或右击仅撤销划词预览，不影响已确认的取词。</summary>
    event EventHandler? PreviewCanceled { add { } remove { } }
    /// <summary>解锁或唤醒时允许重试先前未能安装的常驻监听。</summary>
    event Action? StartupRetryRequested { add { } remove { } }

    /// <summary>
    /// 鼠标左键开始操作时触发。
    /// </summary>
    event EventHandler<Point>? SelectionStarted;

    /// <summary>
    /// 检测到可能的文本选中操作时触发。
    /// </summary>
    event EventHandler<MouseSelectionCompletedEventArgs>? SelectionCompleted;

    /// <summary>
    /// 获取 Hook 是否正在运行。
    /// </summary>
    bool IsRunning { get; }

    /// <summary>重建期间旧线程可能已停止，但原监听请求仍需通过 Stop 显式取消。</summary>
    internal bool IsRequested => IsRunning;

    /// <summary>
    /// 启动 Hook。
    /// </summary>
    /// <returns>是否启动成功。</returns>
    bool Start();

    /// <summary>
    /// 停止 Hook。
    /// </summary>
    void Stop();
}
