using CommunityToolkit.Mvvm.ComponentModel;
using STranslate.Plugin.Ocr.Google.View;
using STranslate.Plugin.Ocr.Google.ViewModel;
using System.Text.Json;
using System.Windows.Controls;

namespace STranslate.Plugin.Ocr.Google;

public class Main : ObservableObject, IOcrPlugin
{
    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    public IEnumerable<LangEnum> SupportedLanguages => Enum.GetValues<LangEnum>();

    public bool SupportBoxPoints() => true;

    public Control GetSettingUI()
    {
        _viewModel ??= new SettingsViewModel(Context, Settings);
        return new SettingsView { DataContext = _viewModel };
    }

    public void Init(IPluginContext context)
    {
        Context = context;
        Settings = context.LoadSettingStorage<Settings>();
    }

    public void Dispose() => _viewModel?.Dispose();

    public string? GetLanguage(LangEnum langEnum) => null;

    public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 构造请求 URL: {Url}/v1/images:annotate?key={ApiKey}
        var uriBuilder = new UriBuilder(Settings.Url)
        {
            Path = "/v1/images:annotate",
            Query = $"key={Uri.EscapeDataString(Settings.ApiKey)}"
        };

        using var content = new GoogleOcrContent(request.ImageData);
        var resp = await Context.HttpService.PostAsync(uriBuilder.Uri.AbsoluteUri, content, null, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(resp))
            throw new Exception("请求结果为空");

        try
        {
            using var document = JsonDocument.Parse(resp);
            return GoogleOcrResponse.Parse(document.RootElement, request);
        }
        catch (JsonException)
        {
            return new OcrResult().Fail("Google OCR 响应格式无效");
        }
    }
}
