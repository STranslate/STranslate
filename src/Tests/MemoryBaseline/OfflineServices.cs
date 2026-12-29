using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using STranslate.Services;
using System.IO;
using System.Windows.Controls;

namespace MemoryBaseline;

// 只替换隔离子进程内的调用，保留服务行、请求调度、结果更新和历史写入。任何真实服务都不应收到请求。
internal static class OfflineServices
{
    public static void PrepareTranslation(TranslateService services, Settings settings, string samples)
    {
        settings.AutoTranslate = false;
        settings.CopyAfterTranslation = CopyAfterTranslation.NoAction;
        settings.SourceLang = LangEnum.English;
        settings.TargetLang = LangEnum.ChineseSimplified;
        var enabled = services.Services.Where(s => s.IsEnabled).ToArray();
        if (enabled.Length != 7 || enabled.Any(s => s.Options?.ExecMode != ExecutionMode.Automatic))
            throw new InvalidDataException();

        var stream = enabled.Single(s => s.MetaData is
            { IsPrePlugin: true, AssemblyName: "STranslate.Plugin.Translate.BigModel" });
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(stream.MetaData.PluginSettingsDirectoryPath, id + ".json"),
            """{"Url":"https://replay.invalid/","ApiKey":"sample.offline"}""");
        var http = new HttpService(new ReplayClientFactory(samples), NullLogger<HttpService>.Instance, settings);
        stream.Plugin.Init(new ReplayContext(stream.MetaData, id, http));
        UseLocalPlugins(enabled.Where(s => s != stream));
    }

    internal static void UseLocalPlugins(IEnumerable<Service> services)
    {
        foreach (var service in services)
        {
            service.Plugin = service.Plugin switch
            {
                ITranslatePlugin => new LocalTranslation(),
                IDictionaryPlugin => new EmptyDictionary(),
                _ => throw new InvalidDataException()
            };
        }
    }

    internal sealed class ReplayContext(PluginMetaData metadata, string id, IHttpService http)
        : PluginContext(metadata, id), IPluginContext
    {
        IHttpService IPluginContext.HttpService => http;
    }

    public static void PrepareImageTranslation(TranslateService translations, OcrService ocr, Settings settings, Action<string> mark)
    {
        var local = ocr.ImageTranslateOcrService;
        var translation = translations.ImageTranslateService;
        if (local?.MetaData is not { IsPrePlugin: true, AssemblyName: "STranslate.Plugin.Ocr.WeChatBuiltIn" } ||
            local.Plugin is not IOcrPlugin plugin || translation?.Plugin is not ITranslatePlugin)
            throw new InvalidDataException();
        settings.ImageTranslateSourceLang = LangEnum.English;
        settings.ImageTranslateTargetLang = LangEnum.ChineseSimplified;
        translation.Plugin = new LocalTranslation();
        local.Plugin = new TimedOcr(plugin, mark);
    }

    private sealed class TimedOcr(IOcrPlugin plugin, Action<string> mark) : IOcrPlugin
    {
        private int _calls;
        public IEnumerable<LangEnum> SupportedLanguages => plugin.SupportedLanguages;
        public bool SupportBoxPoints() => plugin.SupportBoxPoints();
        public void Init(IPluginContext context) => throw new NotSupportedException();
        public Control GetSettingUI() => throw new NotSupportedException();
        public void Dispose() => plugin.Dispose();

        public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
        {
            var result = await plugin.RecognizeAsync(request, cancellationToken);
            if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.Text)) throw new InvalidDataException();
            mark(++_calls == 1 ? "ocr" : "retryOcr");
            return result;
        }
    }

    private sealed class LocalTranslation : TranslatePluginBase
    {
        public override void Init(IPluginContext context) => throw new NotSupportedException();
        public override Control GetSettingUI() => throw new NotSupportedException();
        public override string GetSourceLanguage(LangEnum langEnum) => langEnum.ToString();
        public override string GetTargetLanguage(LangEnum langEnum) => langEnum.ToString();
        public override void Dispose() { }

        public override Task TranslateAsync(TranslateRequest request, TranslateResult result, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Success(request.Text == BaselineSamples.Input
                ? "七点三十分，首班列车驶过河流。下一站是中央车站。"
                : "列车时刻表");
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyDictionary : DictionaryPluginBase
    {
        public override void Init(IPluginContext context) => throw new NotSupportedException();
        public override Control GetSettingUI() => throw new NotSupportedException();
        public override void Dispose() { }
        public override Task TranslateAsync(string content, DictionaryResult result, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
