using STranslate.Core;
using STranslate.Plugin;
using System.Collections.Concurrent;
using System.IO;
using static STranslate.Tests.StreamingTranslationFixture;

namespace STranslate.Tests;

public class StreamingTranslationTests
{
    private static readonly TranslateRequest Request = new("input", LangEnum.English, LangEnum.ChineseSimplified);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstDeltaIsImmediateBurstIsMergedDuringPauseAndFinalTextIsComplete(bool openAI)
    {
        var first = openAI ? "首" : " ";
        var middle = first + new string('中', 128);
        var result = new TranslateResult();
        var updates = new ConcurrentQueue<string>();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        result.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(TranslateResult.Text)) return;
            updates.Enqueue(result.Text);
            if (result.Text == middle) published.TrySetResult();
        };

        async IAsyncEnumerable<string> Response()
        {
            yield return ": processing";
            yield return Delta("");
            if (openAI)
            {
                yield return Delta("<think>");
                yield return Delta("跳过推理");
                yield return Delta("</think>");
                yield return Delta("\n");
            }
            Assert.Empty(updates);
            yield return Delta(first);
            Assert.Equal(first, Assert.Single(updates));
            var frame = Delta("中");
            for (var i = 0; i < 128; i++) yield return frame;

            // 等待已经到达的分片在停顿中发布，不能依赖下一次收包或流结束。
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.InRange(updates.Count, 2, 128);
            yield return Delta("\r\n");
            yield return Delta("尾🚀");
            yield return "data: [DONE]";
        }

        using var fixture = new StreamingTranslationFixture(openAI, Response);
        await fixture.Plugin.TranslateAsync(Request, result);
        Assert.Equal(middle + "\r\n尾🚀", result.Text);
        Assert.Equal(result.Text, updates.Last());
        Assert.All(updates, text => Assert.StartsWith(text, result.Text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CancelledOrFailedStreamNeverFlushesPendingText(bool openAI, bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var result = new TranslateResult();
        string? lastPublished = null;
        async IAsyncEnumerable<string> Response()
        {
            yield return Delta("首");
            yield return Delta("未完成");
            lastPublished = result.Text;
            if (!cancel) throw new IOException("连接中断");
            stop.Cancel();
            // 模拟底层尚未退出，取消后仍有迟到分片。
            await Task.Delay(120);
            yield return Delta("迟到");
        }

        using var fixture = new StreamingTranslationFixture(openAI, Response);
        Task Translate() => fixture.Plugin.TranslateAsync(Request, result, stop.Token);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Translate);
        else
            await Assert.ThrowsAsync<IOException>(Translate);
        Assert.NotNull(lastPublished);
        Assert.Equal(lastPublished, result.Text);
        result.Text = "下一条";
        await Task.Delay(120);
        Assert.Equal("下一条", result.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OlderStreamMayFinishButCannotReplaceNewerVisibleResult(bool openAI)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<string> Response()
        {
            if (paused.Task.IsCompleted)
            {
                yield return Delta("新结果");
                yield break;
            }
            yield return Delta("旧");
            yield return Delta("片段");
            paused.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(5));
            yield return Delta("结束");
        }

        using var fixture = new StreamingTranslationFixture(openAI, Response);
        var plugin = fixture.Plugin;
        var coordinator = new TranslationResultCoordinator(key => key);
        Task<TranslateResult> Start(string input)
        {
            var op = coordinator.BeginAutomaticOperation(input, Request.SourceLang, Request.TargetLang, default);
            Assert.True(op.TryPrepare(plugin));
            return op.TranslateAsync(plugin, op.SourceLang, op.TargetLang);
        }

        var old = Start("old");
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var current = await Start("new");
        Assert.True(current.IsSuccess, current.Text);
        Assert.Equal("新结果", plugin.TransResult.Text);
        resume.SetResult();
        Assert.Equal("旧片段结束", (await old).Text);
        Assert.Equal("新结果", plugin.TransResult.Text);
        Assert.Equal("新结果", coordinator.GetResultContext(plugin.TransResult)?.TranslatedText);
    }
}
