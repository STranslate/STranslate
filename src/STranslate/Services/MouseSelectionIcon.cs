using Microsoft.Extensions.Logging;
using System.Drawing;

namespace STranslate.Services;

internal readonly record struct MouseSelectionIconRequest(Point Point, long Id);

public sealed partial class MouseSelectionService
{
    /// <summary>一次手势只产生一个图标。探测、显示和点击始终绑定同一个请求。</summary>
    private sealed class MouseSelectionIcon(MouseSelectionService owner,
        Func<SelectionGesture, SelectionProof?, CancellationToken, Task<SelectionMatch?>> inspect)
    {
        private const int MaxProbeDurationMs = 500;
        private const int MaxNativeCalls = 2;
        private const int SettleDelayMs = 8;
        private const int BusySettleDelayMs = 50;
        private readonly SemaphoreSlim _nativeSlots = new(MaxNativeCalls, MaxNativeCalls);
        private long _nextId;
        private Request? _current;
        private TaskCompletionSource? _worker;

        private enum Phase { Probing, Visible, Clicked }

        private sealed class Request(long id, SelectionGesture gesture)
        {
            internal readonly long Id = id;
            internal readonly SelectionGesture Gesture = gesture;
            internal readonly CancellationTokenSource Lifetime = new();
            internal Phase Phase;
            internal SelectionProof? Proof;
        }

        // 下面的同步入口均由协调服务在 _stateLock 内调用。
        internal Task WhenIdle => _worker?.Task ?? Task.CompletedTask;
        internal long VisibleId => _current is { Phase: Phase.Visible } visible ? visible.Id : 0;
        internal bool IsVisible(long id) => _current is { Phase: Phase.Visible } visible &&
            visible.Id == id && IsSourceWindow(visible.Gesture.Window);

        internal bool CancelPreview()
        {
            if (_current == null || _current.Phase == Phase.Clicked) return false;
            Reset();
            return true;
        }

        internal void Reset()
        {
            if (_current is not { } current) return;
            _current = null;
            current.Lifetime.Cancel();
            current.Lifetime.Dispose();
        }

        internal MouseSelectionIconRequest? Begin(MouseSelectionCompletedEventArgs e)
        {
            var gesture = new SelectionGesture(e.DownPoint, e.ScreenPoint, e.Window, e.ReleasedAt);
            var rejected = e.Blocked || (e.HasIBeam ? owner.IsExpired(e.ReleasedAt) :
                !gesture.CanStartLookup() || Environment.TickCount64 - e.ReleasedAt >= owner._settings.SelectedTextFetchTimeoutMs);
            // 同一前台窗口的标题栏拖动或过期手势只撤销预览。切窗或新选词仍使已点击的请求失效。
            if (rejected && _current is { Phase: Phase.Clicked } clicked &&
                clicked.Gesture.Window == e.Window && IsSourceWindow(e.Window)) return null;

            Reset();
            if (rejected || !IsSourceWindow(e.Window) || (!e.HasIBeam && !owner._settings.PreferUiaForSelectedText)) return null;
            _current = new(++_nextId, gesture);
            if (e.HasIBeam)
            {
                _current.Phase = Phase.Visible;
                return new(e.ScreenPoint, _current.Id);
            }

            if (_worker == null)
            {
                _worker = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(PreviewLatestAsync);
            }
            return null;
        }

        private async Task PreviewLatestAsync()
        {
            using var activity = App.BeginActivity();
            while (true)
            {
                Request request;
                CancellationToken token;
                lock (owner._stateLock)
                {
                    if (_current is not { Phase: Phase.Probing } latest)
                    {
                        _worker!.TrySetResult();
                        _worker = null;
                        return;
                    }
                    request = latest;
                    token = request.Lifetime.Token;
                }

                var result = await InspectAsync(request, token).ConfigureAwait(false);
                lock (owner._stateLock)
                {
                    if (_current != request) continue;
                    if (result == null || !owner._settings.PreferUiaForSelectedText || !IsSourceWindow(request.Gesture.Window))
                    {
                        Reset();
                        continue;
                    }
                    request.Proof = result.Proof;
                    request.Phase = Phase.Visible;
                }
                owner.RequestIcon(new(request.Gesture.Up, request.Id));
            }
        }

        internal async Task<string?> CaptureAsync(long? id)
        {
            Request request;
            CancellationToken token;
            lock (owner._stateLock)
            {
                if (_current is not { Phase: Phase.Visible } visible || !IsVisible(id ?? visible.Id)) return null;
                request = visible;
                request.Phase = Phase.Clicked;
                token = request.Lifetime.Token;
            }

            try
            {
                string? text;
                if (request.Proof == null)
                    text = await owner.CaptureSelectedTextAsync(request.Gesture.Window, token);
                else
                {
                    // 非标准光标只从已核对的选区读正文，失败时禁止模拟复制。
                    var result = await InspectAsync(request, token);
                    text = result != null && request.Proof.IsSameSelection(result.Proof) ? result.Text : null;
                }
                lock (owner._stateLock)
                    return _current == request && IsSourceWindow(request.Gesture.Window) && !string.IsNullOrWhiteSpace(text)
                        ? text : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            catch (Exception ex)
            {
                owner._logger.LogError(ex, "Failed to capture text after clicking the selection icon.");
                return null;
            }
            finally
            {
                lock (owner._stateLock)
                    if (_current == request) Reset();
            }
        }

        private async Task<SelectionMatch?> InspectAsync(Request request, CancellationToken token)
        {
            using var activity = App.BeginActivity();
            // 预览从松手计时，排队也占用预算。点击重新计时。
            var preview = request.Proof == null;
            var start = preview ? request.Gesture.ReleasedAt : Environment.TickCount64;
            var limit = Math.Min(owner._settings.SelectedTextFetchTimeoutMs, MaxProbeDurationMs);
            var elapsed = Environment.TickCount64 - start;
            var latestStart = Math.Min(limit, SelectionGesture.StartLimitMs);
            if (elapsed < 0 || elapsed >= latestStart || token.IsCancellationRequested) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(limit - (int)elapsed);
            try
            {
                // 先让目标程序处理松手消息。上一次调用尚未退出时，给它很短的收尾时间。
                if (preview)
                {
                    var settle = _nativeSlots.CurrentCount == MaxNativeCalls
                        ? SettleDelayMs : Math.Min(BusySettleDelayMs, limit / 2);
                    if (elapsed < settle)
                        await Task.Delay(settle - (int)elapsed, timeout.Token).ConfigureAwait(false);
                }

                var remaining = latestStart - (Environment.TickCount64 - start);
                if (remaining <= 0 || !await _nativeSlots.WaitAsync((int)remaining, timeout.Token).ConfigureAwait(false))
                    return null;

                var read = ReadOnSlotAsync(request, timeout.Token);
                var result = await read.WaitAsync(timeout.Token).ConfigureAwait(false);
                return timeout.IsCancellationRequested || Environment.TickCount64 - start >= limit ? null : result;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return null; }
        }

        // 取消只结束等待。原生调用必须实际返回后才能归还名额，且在此之前仍可使用自己的等待句柄。
        private async Task<SelectionMatch?> ReadOnSlotAsync(Request request, CancellationToken token)
        {
            using var activity = App.BeginActivity();
            try
            {
                token.ThrowIfCancellationRequested();
                if (request.Proof == null && !request.Gesture.CanStartLookup()) return null;
                if (!IsSourceWindow(request.Gesture.Window) || !owner._settings.PreferUiaForSelectedText) return null;
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                return await inspect(request.Gesture, request.Proof, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            catch (Exception ex)
            {
                owner._logger.LogDebug(ex, "Failed to read the selection.");
                return null;
            }
            finally { _nativeSlots.Release(); }
        }
    }
}
