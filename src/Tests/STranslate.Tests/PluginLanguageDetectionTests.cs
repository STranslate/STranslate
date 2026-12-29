using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using STranslate.Services;
using System.Windows.Controls;

namespace STranslate.Tests;

public class PluginLanguageDetectionTests
{
    [Theory]
    [InlineData("This is a sentence in English.", 0.8, LangEnum.English)]
    [InlineData("这是一段用于检测的中文。", 0.8, LangEnum.ChineseSimplified)]
    [InlineData("English中文", 0.75, LangEnum.English)]
    [InlineData("English中文", 0.8, LangEnum.ChineseSimplified)]
    public async Task DetectSourceLanguageUsesConfiguredLocalDetector(string text, double localDetectorRate, LangEnum expected)
    {
        var detected = await LanguageDetector.DetectSourceLanguageAsync(text, options: CreateOptions(LanguageDetectorType.Local) with { LocalDetectorRate = localDetectorRate });

        Assert.Equal(expected, detected);
    }

    [Fact]
    public async Task DetectSourceLanguageDoesNotApplyTranslationFallback()
    {
        var options = CreateOptions((LanguageDetectorType)(-1));
        const string text = "Sample text";

        var detected = await LanguageDetector.DetectSourceLanguageAsync(text, options: options);
        var translation = await LanguageDetector.GetLanguageAsync(text, LangEnum.Auto, LangEnum.English, options: options);

        Assert.Equal(LangEnum.Auto, detected);
        Assert.False(translation.isSuccess);
        Assert.Equal(options.SourceLangIfAuto, translation.source);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task PluginContextReturnsAutoForBlankText(string text)
    {
        IPluginContext context = new PluginContext(new PluginMetaData(), "test");

        Assert.Equal(LangEnum.Auto, await context.DetectLanguageAsync(text));
    }

    [Fact]
    public async Task PluginContextPropagatesCancellation()
    {
        IPluginContext context = new PluginContext(new PluginMetaData(), "test");
        var cancellationToken = new CancellationToken(canceled: true);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => context.DetectLanguageAsync("Sample text", cancellationToken));

        Assert.Equal(cancellationToken, exception.CancellationToken);
    }

    [Fact]
    public async Task CancelDuringDetectionStopsTtsEvenWhenDetectorReturnsAuto()
    {
        using var cancellation = new CancellationTokenSource();
        var response = new TaskCompletionSource<LangEnum>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = CreateOptions(LanguageDetectorType.Baidu);
        Task<LangEnum> Detect(string text, LangDetectOptions settings, CancellationToken token)
        {
            Assert.Equal("Sample text", text);
            Assert.Equal(options, settings);
            Assert.Equal(cancellation.Token, token);
            return response.Task;
        }

        using var plugin = new TtsPlugin((text, token) =>
            LanguageDetector.DetectSourceLanguageAsync(text, token, options, Detect));
        var playback = TtsService.TryPlayAsync(plugin, "Sample text", cancellation.Token);
        Assert.False(playback.IsCompleted);

        cancellation.Cancel();
        response.SetResult(LangEnum.Auto);

        Assert.False(await playback);
    }

    [Fact]
    public async Task TtsDoesNotTreatPluginTimeoutAsUserCancellation()
    {
        var timeout = new TaskCanceledException("模拟插件请求超时");
        using var plugin = new TtsPlugin((_, _) => Task.FromException(timeout));

        var exception = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            TtsService.TryPlayAsync(plugin, "Sample text", CancellationToken.None));

        Assert.Same(timeout, exception);
    }

    private sealed class TtsPlugin(Func<string, CancellationToken, Task> play) : ITtsPlugin
    {
        public Task PlayAudioAsync(string text, CancellationToken cancellationToken = default) => play(text, cancellationToken);
        public void Init(IPluginContext context) { }
        public Control GetSettingUI() => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static LangDetectOptions CreateOptions(LanguageDetectorType detector) =>
        new(detector, 0.8, LangEnum.Japanese, LangEnum.ChineseSimplified, LangEnum.English);
}
