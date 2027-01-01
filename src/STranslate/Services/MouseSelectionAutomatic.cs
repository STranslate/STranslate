using Microsoft.Extensions.Logging;

namespace STranslate.Services;

public sealed partial class MouseSelectionService
{
    /// <summary>直接与增量模式共用的单次读取和最新候选。仅在同一轮重叠读取中去重。</summary>
    private sealed class MouseSelectionAutomatic(MouseSelectionService owner)
    {
        private const int MaxConfirmationMs = 500;
        private CancellationTokenSource? _session;
        private Request? _active;
        private Request? _next;
        private TaskCompletionSource? _idle;

        internal sealed class Request(nint window, long releasedAt, CancellationToken token, EventHandler<string>? publish)
        {
            internal readonly nint Window = window;
            internal readonly long ReleasedAt = releasedAt;
            internal readonly CancellationToken Token = token;
            internal readonly EventHandler<string>? Publish = publish;
            internal volatile Task<string?>? Read;
            internal TaskCompletionSource? Confirmation;
        }

        // 以下同步入口与模式切换共用 _stateLock。已启动的读取自行收尾，取消不会放行第二个读取。
        internal Task WhenIdle => _idle?.Task ?? Task.CompletedTask;

        internal void Reset()
        {
            _next = null;
            var old = _session;
            _session = null;
            old?.Cancel();
            old?.Dispose();
        }

        internal void OnPress()
        {
            // 尚未读取的候选已被覆盖。第二次按下也不能替前一次未确认的手势作证。
            _next = null;
            if (_active is not { } active || active.Token.IsCancellationRequested) return;
            var read = active.Read;
            if (read == null || active.Confirmation?.Task.IsCompleted == false)
                Reset();
            else if (!read.IsCompletedSuccessfully)
                active.Confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // 返回 true 时由调用方在锁外交付，避免在锁内访问剪贴板或调用订阅者。
        internal bool Enqueue(MouseSelectionCompletedEventArgs e, EventHandler<string>? publish)
        {
            if (!e.HasIBeam || e.Blocked || !IsSourceWindow(e.Window) || owner.IsExpired(e.ReleasedAt))
            {
                Reset();
                return false;
            }

            if (_active is { } active && !active.Token.IsCancellationRequested)
            {
                if (active.Window != e.Window || active.Read == null) Reset();
                else active.Confirmation?.TrySetResult();
            }

            var request = new Request(e.Window, e.ReleasedAt, (_session ??= new()).Token, publish);
            if (_active != null)
            {
                _next = request;
                return false;
            }
            _active = request;
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }

        private async Task<string?> ReadAsync(Request request)
        {
            var text = await owner.CaptureSelectedTextAsync(request.Window, request.Token, request).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;

            // 按下时读取已成功，即使续接仍在排队也保留结果。按下后才返回则只等本次有效松手。
            Task? confirmation;
            lock (owner._stateLock) confirmation = request.Confirmation?.Task;
            if (confirmation != null)
            {
                var wait = Math.Min(MaxConfirmationMs, owner._settings.SelectedTextFetchTimeoutMs);
                try { await confirmation.WaitAsync(TimeSpan.FromMilliseconds(wait), request.Token).ConfigureAwait(false); }
                catch (TimeoutException) { return null; }
            }
            return !request.Token.IsCancellationRequested && IsSourceWindow(request.Window) ? text : null;
        }

        internal async Task DrainAsync()
        {
            using var activity = App.BeginActivity();
            (CancellationToken Session, nint Window, string? Text) previous = default;
            Request? current;
            lock (owner._stateLock) current = _active;
            while (current != null)
            {
                try
                {
                    var text = await ReadAsync(current).ConfigureAwait(false);
                    var result = (current.Token, current.Window, text);
                    if (text != null && !current.Token.IsCancellationRequested && result != previous)
                    {
                        previous = result;
                        current.Publish?.Invoke(owner, text);
                    }
                }
                catch (OperationCanceledException) when (current.Token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    owner._logger.LogError(ex, "Failed to capture selected text from the mouse selection workflow.");
                }

                lock (owner._stateLock)
                {
                    current = _active = _next;
                    _next = null;
                    if (current != null) continue;
                    _idle!.TrySetResult();
                    _idle = null;
                }
            }
        }
    }
}
