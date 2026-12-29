using Microsoft.Extensions.Logging;
using STranslate.Core;
using STranslate.Helpers;
using System.Diagnostics;
using System.Drawing;

namespace STranslate.Services;

/// <summary>
/// 协调常驻鼠标划词和增量翻译对全局鼠标 Hook 的共享使用。
/// </summary>
public sealed partial class MouseSelectionService : IDisposable
{
    private readonly IMouseHookService _mouseHookService;
    private readonly Settings _settings;
    private readonly ILogger<MouseSelectionService> _logger;
    private readonly Func<int, CancellationToken, Task<string?>> _getSelectedTextAsync;
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _captureLock = new(1, 1);
    private bool _directTranslationEnabled;
    private bool _iconEnabled;
    private bool _incrementalEnabled;
    private bool _disposed;
    private long _modeChangedAt;
    private readonly MouseSelectionIcon _icon;
    private CancellationTokenSource? _captureSession;
    private int _captureCount;
    private TaskCompletionSource? _capturesIdle;

    internal Task WhenIdle
    {
        get
        {
            lock (_stateLock)
                return _capturesIdle == null ? _icon.WhenIdle : Task.WhenAll(_icon.WhenIdle, _capturesIdle.Task);
        }
    }
    internal long CurrentIconId { get { lock (_stateLock) return _icon.VisibleId; } }
    internal nint IconWindow { set => _mouseHookService.IconWindow = value; }
    internal event EventHandler<MouseSelectionIconRequest>? IconReady;

    /// <summary>
    /// 初始化鼠标划词协调服务。
    /// </summary>
    /// <param name="mouseHookService">底层全局鼠标 Hook 服务。</param>
    /// <param name="settings">应用配置。</param>
    /// <param name="logger">日志记录器。</param>
    public MouseSelectionService(
        MouseHookService mouseHookService,
        Settings settings,
        ILogger<MouseSelectionService> logger)
        : this(
            mouseHookService,
            settings,
            logger,
            (timeout, cancellation) => ClipboardHelper.GetSelectedTextAsync(timeout, settings.PreferUiaForSelectedText, cancellation),
            MouseSelectionProbe.InspectAsync)
    {
    }

    internal MouseSelectionService(
        IMouseHookService mouseHookService,
        Settings settings,
        ILogger<MouseSelectionService> logger,
        Func<int, Task<string?>> getSelectedTextAsync,
        Func<SelectionGesture, SelectionProof?, CancellationToken, Task<SelectionMatch?>>? inspect = null)
        : this(mouseHookService, settings, logger, (timeout, _) => getSelectedTextAsync(timeout), inspect)
    {
    }

    internal MouseSelectionService(
        IMouseHookService mouseHookService,
        Settings settings,
        ILogger<MouseSelectionService> logger,
        Func<int, CancellationToken, Task<string?>> getSelectedTextAsync,
        Func<SelectionGesture, SelectionProof?, CancellationToken, Task<SelectionMatch?>>? inspect)
    {
        _mouseHookService = mouseHookService;
        _settings = settings;
        _logger = logger;
        _getSelectedTextAsync = getSelectedTextAsync;
        _icon = new(this, inspect ?? MouseSelectionProbe.InspectAsync);
        _settings.PropertyChanged += OnSettingsChanged;
        _mouseHookService.PreviewCanceled += OnPreviewCanceled;
        _mouseHookService.SelectionStarted += OnSelectionStarted;
        _mouseHookService.SelectionCompleted += OnSelectionCompleted;
    }

    /// <summary>
    /// 检测到直接翻译模式的选中文本时触发。
    /// </summary>
    public event EventHandler<string>? TextSelected;

    /// <summary>
    /// 检测到增量翻译模式的选中文本时触发。
    /// </summary>
    public event EventHandler<string>? IncrementalTextSelected;

    /// <summary>
    /// 鼠标左键开始操作时触发。
    /// </summary>
    public event EventHandler<Point>? SelectionStarted;

    /// <summary>
    /// 图标模式下完成文本拖动时触发。
    /// </summary>
    public event EventHandler<Point>? IconRequested;

    /// <summary>
    /// 需要隐藏当前悬浮图标时触发。
    /// </summary>
    public event EventHandler? IconDismissRequested;

    /// <summary>
    /// 常驻鼠标划词功能状态变化时触发。
    /// </summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// 同步常驻鼠标划词功能状态。
    /// </summary>
    /// <param name="directTranslationEnabled">是否启用划词后直接翻译。</param>
    /// <param name="iconEnabled">是否启用划词后悬浮图标。</param>
    /// <returns>底层 Hook 是否成功启动。</returns>
    public bool ApplyPersistentFeatures(bool directTranslationEnabled, bool iconEnabled)
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_directTranslationEnabled == directTranslationEnabled && _iconEnabled == iconEnabled)
                return true;

            var shouldRun = directTranslationEnabled || iconEnabled;
            if (shouldRun && !_mouseHookService.IsRunning && !_mouseHookService.Start())
                return false;

            ResetSelection();
            _directTranslationEnabled = directTranslationEnabled;
            _iconEnabled = iconEnabled;
            if (!shouldRun)
                StopHookWhenIdle();
        }

        IconDismissRequested?.Invoke(this, EventArgs.Empty);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// 开始增量翻译鼠标取词会话。
    /// </summary>
    /// <returns>底层 Hook 是否成功启动。</returns>
    public bool StartIncrementalCapture()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_incrementalEnabled)
                return true;

            if (!_mouseHookService.IsRunning && !_mouseHookService.Start())
                return false;

            ResetSelection();
            _incrementalEnabled = true;
        }

        IconDismissRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// 结束增量翻译鼠标取词会话。
    /// </summary>
    public void StopIncrementalCapture()
    {
        lock (_stateLock)
        {
            if (!_incrementalEnabled)
                return;

            ResetSelection();
            _incrementalEnabled = false;
            StopHookWhenIdle();
        }
    }

    /// <summary>
    /// 用户点击悬浮图标后获取当前选中文本。
    /// </summary>
    /// <returns>选中的文本；取词失败时返回 null。</returns>
    public Task<string?> CaptureIconSelectedTextAsync() => _icon.CaptureAsync(null);

    internal Task<string?> CaptureIconSelectedTextAsync(long id) => _icon.CaptureAsync(id);

    internal bool IsCurrentIcon(long id)
    {
        lock (_stateLock) return _icon.IsVisible(id);
    }

    internal void DismissIcon(long id)
    {
        lock (_stateLock)
            if (id != 0 && _icon.VisibleId == id) _icon.Reset();
    }

    private void RequestIcon(MouseSelectionIconRequest request)
    {
        if (!IsCurrentIcon(request.Id)) return;
        try
        {
            IconReady?.Invoke(this, request);
            IconRequested?.Invoke(this, request.Point);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to request the selection icon.");
        }
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Settings.PreferUiaForSelectedText)) return;
        lock (_stateLock) ResetSelection();
        IconDismissRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ResetSelection()
    {
        _modeChangedAt = Stopwatch.GetTimestamp();
        _icon.Reset();
        // 取消等待中的取词和读取失败后的模拟复制。重新开启也不能复用上一次的结果。
        var old = _captureSession;
        _captureSession = null;
        old?.Cancel();
        old?.Dispose();
    }

    private void OnPreviewCanceled(object? sender, EventArgs e)
    {
        lock (_stateLock)
            if (!_icon.CancelPreview()) return;
        IconDismissRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnSelectionStarted(object? sender, Point point)
    {
        lock (_stateLock)
        {
            _icon.CancelPreview();
        }
        SelectionStarted?.Invoke(this, point);
    }

    private void OnSelectionCompleted(object? sender, MouseSelectionCompletedEventArgs e)
    {
        MouseSelectionIconRequest? icon = null;
        EventHandler<string>? publish = null;
        CancellationToken cancellation = default;
        lock (_stateLock)
        {
            // 已进入派发队列的手势不能被新的模式或取词偏好接管。
            if (_disposed || e.PressedAt < _modeChangedAt || !_mouseHookService.IsRunning) return;
            if (_incrementalEnabled || _directTranslationEnabled)
            {
                if (!e.HasIBeam || e.Blocked || !IsSourceWindow(e.Window) || IsExpired(e.ReleasedAt)) return;
                cancellation = (_captureSession ??= new()).Token;
                if (_captureCount++ == 0) _capturesIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
                publish = _incrementalEnabled ? IncrementalTextSelected : TextSelected;
            }
            else if (_iconEnabled)
                icon = _icon.Begin(e);
        }

        if (cancellation.CanBeCanceled) _ = CaptureAndPublishAsync(e.Window, publish, cancellation);
        if (icon is { } request) RequestIcon(request);
    }

    private static bool IsSourceWindow(nint window) => window == 0 || Win32Helper.GetForegroundWindow() == window;

    private bool IsExpired(long releasedAt) =>
        Environment.TickCount64 - releasedAt > Math.Max(SelectionGesture.StartLimitMs, _settings.SelectedTextFetchTimeoutMs);

    private async Task<string?> CaptureSelectedTextAsync(nint window, CancellationToken cancellation)
    {
        using var activity = App.BeginActivity();
        await _captureLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!IsSourceWindow(window)) return null;
            var timeout = Math.Max(1, _settings.SelectedTextFetchTimeoutMs);
            var text = await _getSelectedTextAsync(timeout, cancellation).ConfigureAwait(false);
            return !cancellation.IsCancellationRequested && IsSourceWindow(window) ? text : null;
        }
        finally { _captureLock.Release(); }
    }

    private async Task CaptureAndPublishAsync(nint window, EventHandler<string>? handler, CancellationToken cancellation)
    {
        try
        {
            var text = await CaptureSelectedTextAsync(window, cancellation).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text) && !cancellation.IsCancellationRequested)
                handler?.Invoke(this, text);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to capture selected text from the mouse selection workflow.");
        }
        finally
        {
            lock (_stateLock)
            {
                if (--_captureCount == 0)
                {
                    _capturesIdle!.TrySetResult();
                    _capturesIdle = null;
                }
            }
        }
    }

    private void StopHookWhenIdle()
    {
        if (!_directTranslationEnabled && !_iconEnabled && !_incrementalEnabled)
            _mouseHookService.Stop();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            ResetSelection();
            _directTranslationEnabled = false;
            _iconEnabled = false;
            _incrementalEnabled = false;
        }

        _settings.PropertyChanged -= OnSettingsChanged;
        _mouseHookService.PreviewCanceled -= OnPreviewCanceled;
        _mouseHookService.SelectionStarted -= OnSelectionStarted;
        _mouseHookService.SelectionCompleted -= OnSelectionCompleted;
        _mouseHookService.Dispose();
    }
}
