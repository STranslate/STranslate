using System.Text;

namespace STranslate.Plugin.Translate;

/// <summary>累积流式文本，并按固定节奏发布到本次请求的结果。</summary>
public sealed class StreamingTextBuffer(TranslateResult result, CancellationToken cancellationToken, string? prefix = null)
    : IAsyncDisposable
{
    private const int IntervalMs = 50;
    private readonly StringBuilder _text = new(prefix);
    private readonly CancellationTokenSource _stop = new();
    private Task? _pending;
    private long _lastPublished = Environment.TickCount64 - IntervalMs;
    private int _publishedLength = prefix?.Length ?? 0;

    /// <summary>追加一个流式文本分片。</summary>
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

    /// <summary>正常结束流并立即发布尚未显示的尾部文本。失败或取消时不补发残缺内容。</summary>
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

    /// <summary>停止并等待尚未完成的延迟发布任务。</summary>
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
