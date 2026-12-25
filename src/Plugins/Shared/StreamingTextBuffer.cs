using System.Text;

namespace STranslate.Plugin.Translate;

/// <summary>每次翻译独立累积文本，只在发布到本次请求的结果时生成快照。</summary>
internal sealed class StreamingTextBuffer(TranslateResult result, CancellationToken cancellationToken, string? prefix = null)
    : IAsyncDisposable
{
    private const int IntervalMs = 50;
    private readonly StringBuilder _text = new(prefix);
    private readonly CancellationTokenSource _stop = new();
    private Task? _pending;
    private long _lastPublished = Environment.TickCount64 - IntervalMs;
    private int _publishedLength = prefix?.Length ?? 0;

    public void Append(string delta)
    {
        lock (_text)
        {
            if (_stop.IsCancellationRequested) return;
            cancellationToken.ThrowIfCancellationRequested();
            _text.Append(delta);
            // 短延时可能在 await 前就已结束，此时赋回的已完成任务不能挡住下一轮刷新。
            if (_pending is { IsCompletedSuccessfully: false }) return;

            var elapsed = Environment.TickCount64 - _lastPublished;
            if (elapsed >= IntervalMs)
                Publish();
            else
                _pending = PublishLaterAsync(IntervalMs - (int)elapsed);
        }
    }

    // 即使下一片迟迟未到，也按时显示已经收到的文本。沿用调用方的同步上下文。
    private async Task PublishLaterAsync(int delay)
    {
        await Task.Delay(delay, _stop.Token).ConfigureAwait(
            ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        lock (_text)
        {
            if (_stop.IsCancellationRequested || cancellationToken.IsCancellationRequested) return;
            Publish();
            _pending = null;
        }
    }

    // 仅在流正常结束时调用。失败、取消只销毁缓冲区，不补发残缺的内容。
    public void Complete()
    {
        lock (_text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Publish();
        }
    }

    private void Publish()
    {
        if (_text.Length == _publishedLength) return;
        _lastPublished = Environment.TickCount64;
        _publishedLength = _text.Length;
        result.Text = _text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (_text)
        {
            _stop.Cancel();
            pending = _pending;
        }
        try
        {
            if (pending is not null) await pending;
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
