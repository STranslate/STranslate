using STranslate.Plugin.Translate.BigModel.View;
using STranslate.Plugin.Translate.BigModel.ViewModel;
using System.Text.Json.Nodes;
using System.Windows.Controls;

namespace STranslate.Plugin.Translate.BigModel;

public partial class Main : TranslatePluginBase, ISharedPromptPlugin
{
    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    private readonly int[] _config = [90, 109, 69, 52, 77, 109, 77, 122, 79, 84, 99, 119, 78, 68, 85, 122, 78, 87, 69, 52, 78, 106, 107, 50, 77, 87, 78, 105, 77, 109, 90, 108, 79, 87, 81, 48, 79, 84, 107, 53, 77, 106, 103, 117, 87, 110, 74, 90, 87, 109, 120, 82, 90, 87, 49, 71, 99, 69, 48, 121, 86, 88, 82, 104, 87, 81, 61, 61];
    internal string GetFallbackKey() => string.Concat(_config.Select(x => (char)x));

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

        var url = UrlHelper.BuildFinalUrl(Settings.Url, "/api/paas/v4/chat/completions", UrlPathMatchRule.ChatGLM);

        // 选择模型
        var model = Settings.Model.Trim();
        model = string.IsNullOrEmpty(model) ? "glm-4" : model;

        // 替换Prompt关键字
        var messages = (request.Prompt ?? PromptSelection.SelectedPrompt).Render(sourceStr, targetStr, request.Text);

        // 温度限定
        var temperature = Math.Clamp(Settings.Temperature, 0, 1);

        var content = new
        {
            model,
            messages,
            temperature,
            stream = true,
            thinking = new
            {
                type = Settings.Thinking ? "enabled" : "disabled"
            }
        };

        var option = CreateOptions(Settings.ApiKey);
        await using var output = new StreamingTextBuffer(result, cancellationToken, result.Text);

        await Context.HttpService.StreamPostAsync(url, content, msg =>
        {
            if (string.IsNullOrEmpty(msg?.Trim()))
                return;

            var preprocessString = msg.Replace("data:", "").Trim();

            // 结束标记
            if (preprocessString.Equals("[DONE]"))
                return;

            string? contentValue;
            try
            {
                var parsedData = JsonNode.Parse(preprocessString);
                contentValue = parsedData?["choices"]?[0]?["delta"]?["content"]?.ToString();
            }
            catch
            {
                // 忽略第三方服务返回的非标准事件，如 ": OPENROUTER PROCESSING"。
                return;
            }

            if (!string.IsNullOrEmpty(contentValue)) output.Append(contentValue);
        }, option, cancellationToken: cancellationToken);

        output.Complete();
    }
}
