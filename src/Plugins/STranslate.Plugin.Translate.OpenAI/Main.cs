using STranslate.Plugin.Translate.OpenAI.View;
using STranslate.Plugin.Translate.OpenAI.ViewModel;
using System.Windows.Controls;

namespace STranslate.Plugin.Translate.OpenAI;

public class Main : TranslatePluginBase, ISharedPromptPlugin
{
    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    public PromptKind PromptKind => PromptKind.Text;
    public IServicePromptSelection PromptSelection { get; set; } = null!;

    public override Control GetSettingUI()
    {
        _viewModel ??= new SettingsViewModel(Context, Settings, this);
        return new SettingsView { DataContext = _viewModel };
    }

    public override string? GetSourceLanguage(LangEnum langEnum) => langEnum switch
    {
        LangEnum.Auto => "Requires you to identify automatically",
        LangEnum.ChineseSimplified => "Simplified Chinese",
        LangEnum.ChineseTraditional => "Traditional Chinese",
        LangEnum.Cantonese => "Cantonese",
        LangEnum.English => "English",
        LangEnum.Japanese => "Japanese",
        LangEnum.Korean => "Korean",
        LangEnum.French => "French",
        LangEnum.Spanish => "Spanish",
        LangEnum.Russian => "Russian",
        LangEnum.German => "German",
        LangEnum.Italian => "Italian",
        LangEnum.Turkish => "Turkish",
        LangEnum.PortuguesePortugal => "Portuguese",
        LangEnum.PortugueseBrazil => "Portuguese",
        LangEnum.Vietnamese => "Vietnamese",
        LangEnum.Indonesian => "Indonesian",
        LangEnum.Thai => "Thai",
        LangEnum.Malay => "Malay",
        LangEnum.Arabic => "Arabic",
        LangEnum.Hindi => "Hindi",
        LangEnum.MongolianCyrillic => "Mongolian",
        LangEnum.MongolianTraditional => "Mongolian",
        LangEnum.Khmer => "Central Khmer",
        LangEnum.NorwegianBokmal => "Norwegian Bokmål",
        LangEnum.NorwegianNynorsk => "Norwegian Nynorsk",
        LangEnum.Persian => "Persian",
        LangEnum.Swedish => "Swedish",
        LangEnum.Polish => "Polish",
        LangEnum.Dutch => "Dutch",
        LangEnum.Ukrainian => "Ukrainian",
        LangEnum.Uzbek => "Uzbek",
        LangEnum.Uyghur => "Uyghur",
        _ => "Requires you to identify automatically"
    };

    public override string? GetTargetLanguage(LangEnum langEnum) => langEnum switch
    {
        LangEnum.Auto => "Requires you to identify automatically",
        LangEnum.ChineseSimplified => "Simplified Chinese",
        LangEnum.ChineseTraditional => "Traditional Chinese",
        LangEnum.Cantonese => "Cantonese",
        LangEnum.English => "English",
        LangEnum.Japanese => "Japanese",
        LangEnum.Korean => "Korean",
        LangEnum.French => "French",
        LangEnum.Spanish => "Spanish",
        LangEnum.Russian => "Russian",
        LangEnum.German => "German",
        LangEnum.Italian => "Italian",
        LangEnum.Turkish => "Turkish",
        LangEnum.PortuguesePortugal => "Portuguese",
        LangEnum.PortugueseBrazil => "Portuguese",
        LangEnum.Vietnamese => "Vietnamese",
        LangEnum.Indonesian => "Indonesian",
        LangEnum.Thai => "Thai",
        LangEnum.Malay => "Malay",
        LangEnum.Arabic => "Arabic",
        LangEnum.Hindi => "Hindi",
        LangEnum.MongolianCyrillic => "Mongolian",
        LangEnum.MongolianTraditional => "Mongolian",
        LangEnum.Khmer => "Central Khmer",
        LangEnum.NorwegianBokmal => "Norwegian Bokmål",
        LangEnum.NorwegianNynorsk => "Norwegian Nynorsk",
        LangEnum.Persian => "Persian",
        LangEnum.Swedish => "Swedish",
        LangEnum.Polish => "Polish",
        LangEnum.Dutch => "Dutch",
        LangEnum.Ukrainian => "Ukrainian",
        LangEnum.Uzbek => "Uzbek",
        LangEnum.Uyghur => "Uyghur",
        _ => "Requires you to identify automatically"
    };

    public override void Init(IPluginContext context)
    {
        Context = context;
        Settings = context.LoadSettingStorage<Settings>();
    }

    public override void Dispose() => _viewModel?.Dispose();

    public override async Task TranslateAsync(TranslateRequest request, TranslateResult result, CancellationToken cancellationToken = default)
    {
        if (GetSourceLanguage(request.SourceLang) is not string sourceStr)
        {
            result.Fail(Context.GetTranslation("UnsupportedSourceLang"));
            return;
        }
        if (GetTargetLanguage(request.TargetLang) is not string targetStr)
        {
            result.Fail(Context.GetTranslation("UnsupportedTargetLang"));
            return;
        }

        var messages = (request.Prompt ?? PromptSelection.SelectedPrompt).Render(sourceStr, targetStr, request.Text);
        await ExecuteStreamingAsync(messages, result, cancellationToken);
    }

    internal async Task ValidateApiAsync(CancellationToken cancellationToken = default)
    {
        var messages = PromptSelection.SelectedPrompt.Render("en-US", "zh-CN", "Hello world");
        await ExecuteStreamingAsync(messages, null, cancellationToken);
    }

    private async Task ExecuteStreamingAsync(
        IReadOnlyCollection<PromptItem> messages,
        TranslateResult? result,
        CancellationToken cancellationToken)
    {
        var apiMode = Settings.ApiMode;
        var url = OpenAIProtocol.BuildFinalUrl(Settings.Url, apiMode);
        var model = string.IsNullOrWhiteSpace(Settings.Model) ? "gpt-4o" : Settings.Model.Trim();
        var temperature = Math.Clamp(Settings.Temperature, 0, 2);
        var content = OpenAIProtocol.CreateRequest(
            apiMode,
            model,
            messages,
            temperature,
            Settings.AdditionalParametersJson,
            Settings.SendTemperature,
            Context.GetTranslation);

        var option = OpenAIProtocol.CreateOptions(Settings.ApiKey);

        // 验证密钥只需确认有有效文本，无需保存译文。
        await using var output = result is null ? null : new StreamingTextBuffer(result, cancellationToken);
        var hasText = false;
        var isThink = false;

        await foreach (var msg in Context.HttpService.StreamPostAsyncEnumerable(
            url,
            content,
            option,
            cancellationToken))
        {
            var streamEvent = OpenAIProtocol.ParseStreamLine(apiMode, msg);
            if (!string.IsNullOrWhiteSpace(streamEvent.ErrorMessage))
                throw new InvalidOperationException(streamEvent.ErrorMessage);

            var contentValue = streamEvent.TextDelta;
            if (string.IsNullOrEmpty(contentValue))
                continue;

            if (contentValue.Trim() == "<think>")
            {
                isThink = true;
                continue;
            }

            if (contentValue.Trim() == "</think>")
            {
                isThink = false;
                continue;
            }

            if (isThink)
                continue;

            // 优化推理内容结束后的前导空白。
            if (!hasText && string.IsNullOrWhiteSpace(contentValue))
                continue;

            hasText = true;
            output?.Append(contentValue);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!hasText)
            throw new InvalidOperationException(Context.GetTranslation("STranslate_Plugin_Translate_OpenAI_NoTextOutput"));

        output?.Complete();
    }
}
