using STranslate.Core;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.ViewModels;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Controls;

namespace STranslate.Tests;

public class LazyExecutionTests
{
    [Fact]
    public void DisabledSpecialTranslationsAreRestoredInOrderAndResolvedIndependently()
    {
        var image = Deferred("image", () => new Translator(), enabled: false);
        var replace = Deferred("replace", () => new Translator(), enabled: false);
        var unused = Deferred("unused", () => new Translator(), enabled: false);
        var ocr = Deferred("ocr", () => new Ocr());
        var (plugins, manager) = Managers(image, ocr, unused, replace);
        var settings = new ServiceSettings
        {
            ImageTranslateSvcID = image.ServiceID, ReplaceSvcID = replace.ServiceID,
            TranSvcDatas = [new("replace", "replace", false), new("image", "image", false), new("unused", "unused", false)]
        };
        using var translations = new TranslateService(plugins, manager, new(plugins), settings, null!);

        Assert.Equal([replace, image, unused], translations.Services);
        Assert.All(manager.AllServices, service => Assert.Null(service.InitializedPlugin));
        var imagePlugin = Assert.IsType<Translator>(translations.GetImageTranslatePlugin());
        Assert.Same(imagePlugin, image.InitializedPlugin);
        Assert.Null(replace.InitializedPlugin);
        var replacePlugin = Assert.IsType<Translator>(translations.GetReplacePlugin());
        Assert.Same(replacePlugin, replace.InitializedPlugin);
        Assert.Same(imagePlugin, translations.GetImageTranslatePlugin());
        Assert.All(translations.Services, service => Assert.False(service.IsEnabled));
        Assert.Null(unused.InitializedPlugin);
        Assert.Null(ocr.InitializedPlugin);
    }

    [Fact]
    public void ImageOcrRetriesTheDisabledSelectionWithoutSwitchingProvidersOnFailure()
    {
        var attempts = 0;
        var selected = Deferred("selected", () => ++attempts == 1 ? throw new InvalidOperationException() : new Ocr(), enabled: false);
        var active = Deferred("active", () => new Ocr());
        var unused = Deferred("unused", () => new Ocr(), enabled: false);
        var (plugins, manager) = Managers(selected, active, unused);
        var settings = new ServiceSettings { ImageTranslateOcrSvcID = selected.ServiceID };
        using var ocr = new OcrService(plugins, manager, new(plugins), settings, null!);

        Assert.Same(selected, ocr.ImageTranslateOcrService);
        Assert.Equal(0, attempts);
        Assert.All(manager.AllServices, service => Assert.Null(service.InitializedPlugin));
        Assert.Null(ocr.GetImageTranslateOcrSvcOrDefault());
        Assert.Null(active.InitializedPlugin);
        Assert.Equal(selected.ServiceID, settings.ImageTranslateOcrSvcID);
        Assert.Equal(1, attempts);
        Assert.True(selected.InitializationFailed);
        var preferred = Assert.IsType<Ocr>(ocr.GetImageTranslateOcrSvcOrDefault());
        Assert.Same(preferred, selected.InitializedPlugin);
        Assert.False(selected.InitializationFailed);
        Assert.Equal(2, attempts);
        Assert.Null(active.InitializedPlugin);
        var normal = Assert.IsType<Ocr>(ocr.GetActiveSvc<IOcrPlugin>());
        Assert.Same(normal, active.InitializedPlugin);
        Assert.False(selected.IsEnabled);
        Assert.Equal([selected, active], ocr.GetImageTranslateOcrServices(queryCapabilities: false).Candidates);
        Assert.Null(unused.InitializedPlugin);
        Assert.Equal([selected, active, unused], ocr.GetImageTranslateOcrServices(queryCapabilities: true).Candidates);
        Assert.IsType<Ocr>(unused.InitializedPlugin);
    }

    [Fact]
    public void ExpandingOcrMenuDoesNotRetryFailedSelectionUntilNextRequest()
    {
        var attempts = 0;
        var selected = Deferred("selected", () => ++attempts == 1 ? throw new InvalidOperationException() : new Ocr(), enabled: false);
        var active = Deferred("active", () => new Ocr());
        var (plugins, manager) = Managers(selected, active);
        var settings = new ServiceSettings { ImageTranslateOcrSvcID = selected.ServiceID };
        using var ocr = new OcrService(plugins, manager, new(plugins), settings, null!);

        var menu = ocr.GetImageTranslateOcrServices(queryCapabilities: true);
        Assert.Equal(1, attempts);
        Assert.Null(menu.Selected);
        Assert.Same(selected, ocr.ImageTranslateOcrService);
        Assert.Same(active, Assert.Single(menu.Candidates));
        var retry = ocr.GetImageTranslateOcrServices(queryCapabilities: false);
        Assert.Equal(2, attempts);
        Assert.Same(selected, retry.Selected);
        Assert.Contains(selected, retry.Candidates);
        Assert.Same(selected.InitializedPlugin, retry.Selected!.InitializedPlugin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableCoordinatesNeverRedirectImagesToAnotherProvider(bool throws)
    {
        var calls = 0;
        var selected = Deferred("local", () => new Ocr(() =>
        {
            calls++;
            return throws ? throw new InvalidOperationException() : false;
        }), enabled: false);
        var active = Deferred("cloud", () => new Ocr());
        var (plugins, manager) = Managers(selected, active);
        var settings = new ServiceSettings { ImageTranslateOcrSvcID = selected.ServiceID };
        using var ocr = new OcrService(plugins, manager, new(plugins), settings, null!);

        Assert.Null(ocr.GetImageTranslateOcrSvcOrDefault());
        Assert.Null(ocr.GetImageTranslateOcrServices(queryCapabilities: false).Selected);
        Assert.Null(active.InitializedPlugin);
        var menu = ocr.GetImageTranslateOcrServices(queryCapabilities: true);
        Assert.Null(menu.Selected);
        Assert.Same(active, Assert.Single(menu.Candidates));
        Assert.Null(ocr.GetImageTranslateOcrSvcOrDefault());
        Assert.Equal(4, calls);
        Assert.Equal(selected.ServiceID, settings.ImageTranslateOcrSvcID);
        Assert.Same(selected, ocr.ImageTranslateOcrService);
    }

    [Fact]
    public void UnconfiguredImageOcrStillUsesTheFirstEnabledProviderWithCoordinates()
    {
        var disabled = Deferred("disabled", () => new Ocr(), enabled: false);
        var textOnly = Deferred("text", () => new Ocr(() => false));
        var active = Deferred("active", () => new Ocr());
        var (plugins, manager) = Managers(disabled, textOnly, active);
        using var ocr = new OcrService(plugins, manager, new(plugins), new(), null!);

        Assert.Same(active, ocr.GetImageTranslateOcrServiceOrDefault());
        Assert.Null(disabled.InitializedPlugin);
        Assert.Same(active, ocr.GetImageTranslateOcrServices(queryCapabilities: true).Selected);
        Assert.Null(ocr.ImageTranslateOcrService);
    }

    [Fact]
    public void AutomaticBatchSkipsFailedAndInactiveServicesAndPublishesCacheOnFirstUse()
    {
        var attempts = 0;
        var failing = Deferred("retry", () => ++attempts == 1 ? throw new InvalidOperationException() : new Translator());
        var cached = Deferred("cached", () => new Translator());
        var manual = Deferred("manual", () => new Translator());
        manual.Options!.ExecMode = ExecutionMode.Manual;
        var pinned = Deferred("pinned", () => new Translator());
        pinned.Options!.ExecMode = ExecutionMode.Pinned;
        var disabled = Deferred("disabled", () => new Translator(), enabled: false);
        Service[] services = [failing, cached, manual, pinned, disabled];
        var coordinator = new TranslationResultCoordinator(key => key);
        TranslationOperation Begin() => coordinator.BeginAutomaticOperation("hello", LangEnum.English,
            LangEnum.ChineseSimplified, CancellationToken.None);
        var operation = Begin();
        var data = new HistoryData(cached) { TransResult = new() { Text = "你好" } };
        data.ApplyPreprocessingContext(operation, LangEnum.English, LangEnum.ChineseSimplified);
        var history = new HistoryModel { SourceText = "hello", Data = [data] };

        Assert.True(history.HasData(cached));
        Assert.True(history.CanCompleteFromStoredContexts([cached]));
        Assert.Empty(coordinator.GetPreparedRequests(services, "hello"));
        Assert.All(services, service =>
        {
            Assert.False(MainWindowViewModel.IsServiceProcessing(service));
            Assert.Null(service.InitializedPlugin);
        });
        var batch = MainWindowViewModel.PrepareAutomaticServices(services, operation);
        Assert.Same(cached, Assert.Single(batch));
        Assert.Empty(MainWindowViewModel.PopulateResultsFromCache(history, batch, operation));
        var plugin = Assert.IsType<Translator>(cached.InitializedPlugin);
        Assert.Equal("你好", plugin.TransResult.Text);
        Assert.Equal(1, attempts);
        Assert.Equal([failing, cached], MainWindowViewModel.PrepareAutomaticServices(services, Begin()));
        Assert.Equal(2, attempts);
        Assert.Same(plugin, cached.InitializedPlugin);
        Assert.Null(manual.InitializedPlugin);
        Assert.Null(pinned.InitializedPlugin);
        Assert.Null(disabled.InitializedPlugin);
    }

    private static Service Deferred<T>(string id, Func<T> create, bool enabled = true) where T : class, IPlugin => new()
    {
        MetaData = new() { PluginID = id, PluginType = typeof(T), Name = id },
        ServiceID = id, IsEnabled = enabled, Options = new(),
        RuntimeFactory = _ => (create(), null!)
    };

    // 只提供已发现的插件和服务，避免创建或清理宿主共享的插件目录。
    internal static (PluginManager, ServiceManager) Managers(params Service[] services)
    {
        var plugins = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
        var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(PluginManager).GetField("_pluginMetaDatas", flags)!.SetValue(plugins, services.Select(s => s.MetaData).ToList());
        typeof(ServiceManager).GetField("_services", flags)!.SetValue(manager, services.ToList());
        return (plugins, manager);
    }

    private sealed class Translator : TranslatePluginBase
    {
        public override void Init(IPluginContext context) { }
        public override Control GetSettingUI() => throw new NotSupportedException();
        public override string? GetSourceLanguage(LangEnum language) => language.ToString();
        public override string? GetTargetLanguage(LangEnum language) => language.ToString();
        public override Task TranslateAsync(TranslateRequest request, TranslateResult result,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class Ocr(Func<bool>? supportsBoxPoints = null) : IOcrPlugin
    {
        public IEnumerable<LangEnum> SupportedLanguages => [LangEnum.English];
        public bool SupportBoxPoints() => supportsBoxPoints?.Invoke() ?? true;
        public void Init(IPluginContext context) { }
        public Control GetSettingUI() => throw new NotSupportedException();
        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
