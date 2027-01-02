using STranslate.Plugin.Ocr.WeChatBuiltIn.View;
using STranslate.Plugin.Ocr.WeChatBuiltIn.ViewModel;
using System.IO;
using System.Windows.Controls;
using WeChatOcr;

namespace STranslate.Plugin.Ocr.WeChatBuiltIn;

public class Main : IOcrPlugin
{
    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    public IEnumerable<LangEnum> SupportedLanguages =>
    [
        LangEnum.Auto,
        LangEnum.ChineseSimplified,
        LangEnum.ChineseTraditional,
        LangEnum.English,
    ];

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

        // 设置必要依赖数据目录
        var pluginName = Path.GetFileNameWithoutExtension(System.Reflection.Assembly.GetExecutingAssembly().Location);
        var baseLocation = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins", pluginName);
        DataLocation.SetBaseDirectory(baseLocation);
    }

    public void Dispose() { }

    public string? GetLanguage(LangEnum langEnum) => null;

    public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tcs = new TaskCompletionSource<OcrResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var ocr = new ImageOcr();
        ocr.Run(request.ImageData, (path, result) =>
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // 临时文件清理失败不影响识别结果。
            }

            tcs.TrySetResult(ParseResponse(result));
        }, ImageType.Png);

        var finalResult = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        if (_viewModel != null)
            _viewModel.UseCount++;
        return finalResult;
    }

    internal static OcrResult ParseResponse(WeChatOcrResult? response)
    {
        var result = new OcrResult();
        if (response?.OcrResult?.SingleResult is not { } lines)
            return result.Fail("微信 OCR 响应为空");

        foreach (var line in lines)
        {
            // WeChatOcr 已解码 UTF-8。词明细可能不完整，原文始终取整行。
            if (string.IsNullOrEmpty(line?.SingleStrUtf8))
                continue;

            var box = ReadBox(line.SinglePos?.Pos);
            if (box.Count == 0 && line.Right > line.Left && line.Bottom > line.Top &&
                float.IsFinite(line.Right - line.Left) && float.IsFinite(line.Bottom - line.Top))
                box = [new(line.Left, line.Top), new(line.Right, line.Top),
                    new(line.Right, line.Bottom), new(line.Left, line.Bottom)];

            result.OcrContents.Add(new OcrContent
            {
                Text = line.SingleStrUtf8,
                RecognitionConfidence = line.SingleRate is > 0 and <= 1 ? line.SingleRate : null,
                BoxPoints = box,
                Words = (line.OneResult ?? []).Where(word => !string.IsNullOrWhiteSpace(word?.OneStrUtf8))
                    .Select(word => new OcrContent { Text = word.OneStrUtf8!, BoxPoints = ReadBox(word.OnePos?.Pos) })
                    .ToArray()
            });
        }
        return result;
    }

    private static List<BoxPoint> ReadBox(List<Pos>? points)
    {
        // 部分版本只返回一个起点，不能当成完整的词框。
        if (points is not { Count: 4 } || points.Exists(point => point == null))
            return [];
        var box = points.ConvertAll(point => new BoxPoint(point.X, point.Y));
        return BoxPoint.IsValidQuadrilateral(box) ? box : [];
    }
}
