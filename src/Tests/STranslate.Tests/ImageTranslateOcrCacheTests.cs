using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.ViewModels;
using System.Collections.Concurrent;
using System.Windows.Controls;
using Bitmap = System.Drawing.Bitmap;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class ImageTranslateOcrCacheTests
{
    [Fact]
    public Task LayoutAndTranslationChangesUseTheOriginalLinesAndNeverTranslateOldTranslations() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var model = window.Model;
        var first = Line("Hello", 0, 0, 80);
        var result = Structured(first, Line("world", 0, 24, 80));
        window.Reader.Read = () => Task.FromResult(result);
        await window.OpenAsync();
        Assert.Equal("译-Hello world", model.Result);
        Assert.Empty(result.OcrContents);
        var source = model.SourceImage;
        model.SwitchImageCommand.Execute(null);
        var annotation = model.DisplayImage;

        first.Text = "插件复用返回值";
        first.BoxPoints.Clear();
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal($"译-Hello{Environment.NewLine}译-world", model.Result);
        Assert.Same(source, model.SourceImage);
        Assert.NotSame(annotation, model.DisplayImage);
        Assert.Equal(2, model.ResultOverlay!.Items.Count);
        var words = model.OriginalSelectionWords;

        model.Settings.ImageTranslateTargetLang = LangEnum.Japanese;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Same(words, model.OriginalSelectionWords);
        Assert.Equal(2, window.Translator.Requests.Count(request => request.TargetLang == LangEnum.Japanese));
        Assert.DoesNotContain(window.Translator.Requests, request => request.Text.StartsWith("译-"));
        model.SelectedTranslateEngine = window.OtherTranslator;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal($"另-Hello{Environment.NewLine}另-world", model.Result);
        Assert.Single(window.Reader.Requests);
    });

    [Fact]
    public Task FailedRetranslationUsesTheFlatSnapshotAndClearsPreviousOverlays() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var source = new OcrResult { OcrContents = [Line("First", 0, 0, 80), new() { Text = "Second" }] };
        window.Reader.Read = () => Task.FromResult(source);
        var model = window.Model;
        await window.OpenAsync();
        Assert.Equal($"译-First{Environment.NewLine}译-Second", model.Result);
        Assert.Equal($"First{Environment.NewLine}Second", source.Text);
        Assert.True(model.CanPin);

        source.OcrContents.Clear();
        window.Translator.Pending = _ => throw new InvalidOperationException();
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal($"First{Environment.NewLine}Second", model.Result);
        Assert.Empty(model.ResultOverlay!.Items);
        Assert.False(model.CanPin);
        Assert.Single(window.Reader.Requests);
    });

    [Fact]
    public Task CachedStructuredWordsKeepTheirCoordinatesAndProjectionIdentity() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var line = Line("Open Save", 0, 0, 120);
        line.Words = [Line("Open", 0, 0, 40), Line("Save", 80, 0, 40)];
        var result = Structured(line);
        Utilities.PrepareOcrResult(result);
        window.Reader.Read = () => Task.FromResult(result);
        await window.OpenAsync();
        Assert.Equal("译-Open Save", window.Model.Result);

        line.Words[0].Text = "changed";
        line.Words[1].BoxPoints.Clear();
        window.Model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.Smart;
        await window.Model.ExecuteCommand.ExecutionTask!;
        Assert.Equal($"译-Open{Environment.NewLine}译-Save", window.Model.Result);
        Assert.Single(window.Reader.Requests);
    });

    [Fact]
    public Task DisablingAutomaticReflowWaitsForRetryAndRecognitionChangesInvalidateTheCache() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var model = window.Model;
        await window.OpenAsync();
        var first = model.ExecuteCommand.ExecutionTask;
        model.Settings.ImageTranslateOnLayoutChanged = false;
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        Assert.Same(first, model.ExecuteCommand.ExecutionTask);
        await model.ReExecuteCommand.ExecuteAsync(null);
        Assert.Equal(2, window.Reader.Requests.Count);

        model.Settings.ImageTranslateOcrLanguage = LangEnum.Japanese;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal(LangEnum.Japanese, window.Reader.Requests[2].Language);
        model.Settings.ImageQuality = ImageQuality.High;
        model.Settings.ImageTranslateOnLayoutChanged = true;
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.Auto;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.True(window.Reader.Requests[3].ImageData.AsSpan().StartsWith("BM"u8));

        var replacement = new Reader();
        model.SelectedOcrEngine!.Plugin = replacement;
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.Smart;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Single(replacement.Requests);
        model.SelectedOcrEngine = window.OtherReader;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Single(((Reader)window.OtherReader.Plugin).Requests);
    });

    [Fact]
    public void SnapshotAndHostProjectionPreserveOcrHintsIndependentlyFromPluginObjects()
    {
        var reader = new Reader();
        var options = new ImageTranslateOcrOptions(Engine("one", reader), reader, LangEnum.Auto, ImageQuality.Low, null);
        var line = Line("AA", 0, 0, 40);
        line.IsVertical = true;
        line.RecognitionConfidence = 0.6f;
        line.BreakAfter = OcrBreakType.LineBreak;
        line.Words = [Line("A", 0, 0, 20), Line("A", 20, 0, 20)];
        line.Words[1].RecognitionConfidence = 0.4f;
        var result = Structured(line);
        var region = result.Regions[0];
        region.RecognitionConfidence = 0.8f;
        region.BlockType = "TEXT";
        region.Paragraphs[0].RecognitionConfidence = 0.7f;
        Utilities.PrepareOcrResult(result);

        var saved = new ImageTranslateOcrSnapshot(options, result).Result;
        line.Words[1].RecognitionConfidence = null;
        line.BreakAfter = OcrBreakType.None;
        region.BlockType = null;
        var projected = Assert.Single(saved.OcrContents);
        var cached = saved.Regions[0].Paragraphs[0].Lines[0];
        Assert.Equal("TEXT", saved.Regions[0].BlockType);
        Assert.Equal(0.8f, saved.Regions[0].RecognitionConfidence);
        Assert.Equal(0.7f, projected.RecognitionConfidence);
        Assert.True(projected.IsVertical);
        Assert.Equal(0.6f, cached.RecognitionConfidence);
        Assert.Equal(OcrBreakType.LineBreak, cached.BreakAfter);
        Assert.Same(projected.Words[1], cached.Words[1]);
        Assert.Equal(0.4f, cached.Words[1].RecognitionConfidence);
        var block = Assert.Single(OcrLayoutAnalyzer.AnalyzeBlocks(saved, LayoutAnalysisMode.NoMerge));
        Assert.Equal(0.6f, block.ToOcrContent().RecognitionConfidence);
    }

    [Fact]
    public void MatchingRequiresBothServiceIdentityAndTemplateContents()
    {
        var reader = new Reader();
        SharedPrompt Prompt(string id, string content) => new(id, "模板", PromptKind.Ocr, [new("user", content)]);
        var options = new ImageTranslateOcrOptions(Engine("one", reader), reader, LangEnum.Auto,
            ImageQuality.Low, Prompt("a", "one"));
        var snapshot = new ImageTranslateOcrSnapshot(options, Structured(Line("Hello", 0, 0, 80)));
        Assert.True(snapshot.Matches(options with { Prompt = Prompt("a", "one") }));
        Assert.False(snapshot.Matches(options with { Prompt = Prompt("a", "two") }));
        Assert.False(snapshot.Matches(options with { Prompt = Prompt("b", "one") }));
        Assert.False(snapshot.Matches(options with { Service = Engine("one", reader) }));
    }

    [Fact]
    public Task SameIdReplacementRefreshesTheCandidateSelectionAndRecognition() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        window.OcrService.ImageTranslateOcrService = null;
        await window.OpenAsync();
        var previous = window.OtherReader;
        var replacement = Engine(previous.ServiceID, previous.Plugin);
        window.OcrService.Services[window.OcrService.Services.IndexOf(previous)] = replacement;

        var model = window.Model;
        Assert.Same(replacement, model.SelectedOcrEngine);
        Assert.Contains(model.OcrEngines, engine => ReferenceEquals(engine, replacement));
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal(2, ((Reader)replacement.Plugin).Requests.Count);
    });

    [Fact]
    public Task LosingDedicatedOcrRequiresExplicitRetryBeforeUsingTheFallback() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        await window.OpenAsync();
        window.OcrService.ImageTranslateOcrService = null;
        window.Model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        await window.Model.ExecuteCommand.ExecutionTask!;
        var fallback = (Reader)window.OtherReader.Plugin;
        Assert.Empty(fallback.Requests);
        Assert.Single(window.Reader.Requests);

        await window.Model.ReExecuteCommand.ExecuteAsync(null);
        Assert.Single(fallback.Requests);
        Assert.Equal("译-Hello", window.Model.Result);
    });

    [Fact]
    public Task FailedRetryAndCancelledCachedTranslationRequireNewRecognition() => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var model = window.Model;
        await window.OpenAsync();
        window.Reader.Read = () => Task.FromResult(new OcrResult().Fail("失败"));
        await model.ReExecuteCommand.ExecuteAsync(null);
        Assert.Empty(model.Result);
        Assert.Null(model.ResultOverlay);
        window.Reader.Read = () => Task.FromResult(Structured(Line("after", 0, 0, 80)));
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal("译-after", model.Result);

        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Translator.Pending = token => { started.SetResult(token); return finish.Task; };
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.Auto;
        var token = await started.Task;
        model.ExecuteCancelCommand.Execute(null);
        finish.SetResult();
        await model.ExecuteCommand.ExecutionTask!;
        Assert.True(token.IsCancellationRequested);
        Assert.Empty(model.Result);
        Assert.Equal(3, window.Reader.Requests.Count);
        window.Translator.Pending = null;
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.Smart;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal(4, window.Reader.Requests.Count);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LateOcrCannotReplaceANewerImageOrRestoreAClosedWindow(bool close) => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var late = new TaskCompletionSource<OcrResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Reader.Read = () => late.Task;
        var previous = window.OpenAsync();
        var model = window.Model;
        if (close)
            model.Dispose();
        else
        {
            window.Reader.Read = () => Task.FromResult(Structured(Line("new", 0, 0, 80)));
            await window.OpenAsync();
        }
        late.SetResult(Structured(Line("old", 0, 0, 80)));
        await previous;
        model.Settings.LayoutAnalysisMode = LayoutAnalysisMode.NoMerge;
        await model.ExecuteCommand.ExecutionTask!;
        Assert.Equal(close ? string.Empty : "译-new", model.Result);
        Assert.Equal(close, model.SourceImage == null);
        Assert.Equal(close ? 1 : 2, window.Reader.Requests.Count);
        Assert.False(model.IsExecuting);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LateCachedTranslationCannotReplaceANewerImageOrRestoreAClosedWindow(bool close) => RunAsync(async () =>
    {
        using var window = new TestWindow();
        var model = window.Model;
        await window.OpenAsync();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Translator.Pending = token => { started.SetResult(token); return finish.Task; };
        model.Settings.ImageTranslateTargetLang = LangEnum.Japanese;
        var pending = model.ExecuteCommand.ExecutionTask!;
        var token = await started.Task;
        Assert.False(model.CanPin);
        Assert.Single(window.Reader.Requests);
        if (close)
            model.Dispose();
        else
        {
            window.Translator.Pending = null;
            window.Reader.Read = () => Task.FromResult(Structured(Line("new", 0, 0, 80)));
            await window.OpenAsync();
        }
        finish.SetResult();
        await pending;
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(close ? string.Empty : "译-new", model.Result);
        Assert.Equal(close ? 1 : 2, window.Reader.Requests.Count);
        Assert.False(model.IsExecuting);
    });

    private static Task RunAsync(Func<Task> test)
    {
        Task execution = null!;
        WpfUiCollection.Run(() => execution = test());
        return execution.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static Service Engine(string id, IPlugin plugin) => new()
    {
        ServiceID = id, Plugin = plugin, MetaData = new() { PluginID = id, Name = id, PluginType = plugin.GetType() }
    };

    private static OcrContent Line(string text, int x, int y, int width) => new()
    {
        Text = text, BoxPoints = [new(x, y), new(x + width, y), new(x + width, y + 20), new(x, y + 20)]
    };

    private static OcrResult Structured(params OcrContent[] lines) => new()
    {
        Regions = [new() { Paragraphs = [new() { Lines = [.. lines] }] }]
    };

    private sealed class TestWindow : IDisposable
    {
        internal Reader Reader { get; } = new();
        internal Translator Translator { get; } = new("译");
        internal Service OtherReader { get; } = Engine("other", new Reader());
        internal Service OtherTranslator { get; } = Engine("second", new Translator("另"));
        internal OcrService OcrService { get; }
        private readonly TranslateService _translateService;
        private readonly Snackbar _snackbar = new();
        internal ImageTranslateWindowViewModel Model { get; }

        internal TestWindow()
        {
            var local = Engine("local", Reader);
            local.IsEnabled = false;
            var (plugins, services) = LazyExecutionTests.Managers(local, OtherReader, Engine("first", Translator), OtherTranslator);
            var settings = new ServiceSettings { ImageTranslateOcrSvcID = "local", ImageTranslateSvcID = "first" };
            settings.SetStorage(new InMemoryStorage());
            var i18n = new Internationalization(NullLogger<Internationalization>.Instance, plugins);
            OcrService = new(plugins, services, new(plugins), settings, i18n);
            _translateService = new(plugins, services, new(plugins), settings, i18n);
            Model = new(NullLogger<ImageTranslateWindowViewModel>.Instance, new Settings
            {
                ImageTranslateSourceLang = LangEnum.English, ImageTranslateTargetLang = LangEnum.ChineseSimplified,
                LayoutAnalysisMode = LayoutAnalysisMode.Provider
            }, null!, null!, null!, OcrService, _translateService, new TextPreprocessingService(), null!, i18n, _snackbar, null!);
        }

        internal async Task OpenAsync()
        {
            using var image = new Bitmap(120, 60);
            await Model.ExecuteCommand.ExecuteAsync(image);
        }

        public void Dispose()
        {
            Model.Dispose();
            OcrService.Dispose();
            _translateService.Dispose();
            _snackbar.Dispose();
        }
    }

    private sealed class InMemoryStorage : AppStorage<ServiceSettings>
    {
        public override void Save() { }
    }

    private sealed class Reader : IOcrPlugin
    {
        internal List<OcrRequest> Requests { get; } = [];
        internal Func<Task<OcrResult>> Read = () => Task.FromResult(Structured(Line("Hello", 0, 0, 80)));
        public IEnumerable<LangEnum> SupportedLanguages => [LangEnum.English, LangEnum.Japanese];
        public bool SupportBoxPoints() => true;
        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Read();
        }
        public Control GetSettingUI() => throw new NotSupportedException();
        public void Init(IPluginContext context) { }
        public void Dispose() { }
    }

    private sealed class Translator(string prefix) : TranslatePluginBase
    {
        internal ConcurrentBag<TranslateRequest> Requests { get; } = [];
        internal Func<CancellationToken, Task>? Pending;
        public override async Task TranslateAsync(TranslateRequest request, TranslateResult result, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (Pending != null) await Pending(cancellationToken);
            result.Success($"{prefix}-{request.Text}");
        }
        public override string? GetSourceLanguage(LangEnum language) => language.ToString();
        public override string? GetTargetLanguage(LangEnum language) => language.ToString();
        public override Control GetSettingUI() => throw new NotSupportedException();
        public override void Init(IPluginContext context) { }
        public override void Dispose() { }
    }
}
