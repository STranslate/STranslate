using CommunityToolkit.Mvvm.ComponentModel;
using STranslate.Plugin.Ocr.Youdao.View;
using STranslate.Plugin.Ocr.Youdao.ViewModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;

namespace STranslate.Plugin.Ocr.Youdao;

public class Main : ObservableObject, IOcrPlugin
{
    private const string Url = "https://openapi.youdao.com/ocrapi";

    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    public IEnumerable<LangEnum> SupportedLanguages =>
    [
        LangEnum.Auto,
        LangEnum.ChineseSimplified,
        LangEnum.ChineseTraditional,
        LangEnum.English,
        LangEnum.Japanese,
        LangEnum.Korean,
        LangEnum.French,
        LangEnum.Spanish,
        LangEnum.Russian,
        LangEnum.German,
        LangEnum.Italian,
        LangEnum.Turkish,
        LangEnum.PortuguesePortugal,
        LangEnum.PortugueseBrazil,
        LangEnum.Indonesian,
        LangEnum.Thai,
        LangEnum.Malay,
        LangEnum.Arabic,
        LangEnum.Hindi,
        LangEnum.MongolianCyrillic,
        LangEnum.MongolianTraditional,
        LangEnum.Khmer,
        LangEnum.NorwegianBokmal,
        LangEnum.NorwegianNynorsk,
        LangEnum.Swedish,
        LangEnum.Polish,
        LangEnum.Dutch,
        LangEnum.Ukrainian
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
    }

    public void Dispose() => _viewModel?.Dispose();

    public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        var target = LangConverter(request.Language)
            ?? throw new Exception($"unsupportted language[{request.Language}]");

        var base64Str = Convert.ToBase64String(request.ImageData);
        var formData = new Dictionary<string, string>
        {
            { "img", base64Str },
            { "langType", target },
            { "detectType", "10012" },
            { "imageType", "1" },
            { "docType", "json" }
        };
        AddAuthParams(Settings.AppKey, Settings.AppSecret, formData);

        var resp = await Context.HttpService.PostFormAsync(Url, formData, null, cancellationToken);
        if (string.IsNullOrEmpty(resp))
            throw new Exception("请求结果为空");

        return ParseResponse(resp);
    }

    internal static OcrResult ParseResponse(string resp)
    {
        var ocrResult = new OcrResult();
        JsonObject? parsedData;
        try
        {
            parsedData = JsonNode.Parse(resp) as JsonObject;
        }
        catch (JsonException)
        {
            parsedData = null;
        }
        if (parsedData == null)
            return ocrResult.Fail("有道 OCR 响应格式无效");

        if (parsedData["errorCode"]?.ToString() != "0")
            return ocrResult.Fail(parsedData["msg"]?.ToString() ?? "有道 OCR 请求失败");

        if (parsedData["Result"] is not JsonObject data || data["regions"] is not JsonArray regions)
            return ocrResult;

        foreach (var region in regions.OfType<JsonObject>())
        {
            if (region["lines"] is not JsonArray lines)
                continue;

            // 有道的每个 region 对应一个段落，普通 OCR 仍按原顺序输出行。
            var paragraph = new OcrParagraph { BoxPoints = ParseBox(region["boundingBox"]?.ToString()) };
            bool? vertical = region["dir"]?.ToString() switch { "v" => true, "h" => false, _ => null };
            foreach (var line in lines.OfType<JsonObject>())
            {
                var text = (line["text"] as JsonValue)?.ToString();
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                var content = new OcrContent
                {
                    Text = text,
                    IsVertical = vertical,
                    BoxPoints = ParseBox(line["boundingBox"]?.ToString()),
                    Words = line["words"] is JsonArray words ? words.OfType<JsonObject>()
                        .Where(word => word["word"] is JsonValue value && !string.IsNullOrWhiteSpace(value.ToString()))
                        .Select(word => new OcrContent
                        {
                            Text = word["word"]!.ToString(),
                            IsVertical = vertical,
                            BoxPoints = ParseBox(word["boundingBox"]?.ToString())
                        }).ToArray() : []
                };
                paragraph.Lines.Add(content);
                ocrResult.OcrContents.Add(content);
            }
            if (paragraph.Lines.Count > 0)
                ocrResult.Regions.Add(new OcrRegion { BoxPoints = paragraph.BoxPoints, Paragraphs = [paragraph] });
        }

        return ocrResult;
    }

    private static List<BoxPoint> ParseBox(string? location)
    {
        // 服务商按左上、右上、右下、左下返回四对坐标。坐标残缺时仍保留行文本。
        var parts = location?.Split(',');
        if (parts is not { Length: 8 })
            return [];

        var points = new List<BoxPoint>(4);
        for (var i = 0; i < 8; i += 2)
        {
            if (!int.TryParse(parts[i], out var x) || !int.TryParse(parts[i + 1], out var y))
                return [];
            points.Add(new BoxPoint(x, y));
        }
        return BoxPoint.IsValidQuadrilateral(points) ? points : [];
    }

    /// <summary>
    ///     https://ai.youdao.com/DOCSIRMA/html/ocr/api/tyocr/index.html
    /// </summary>
    public string? LangConverter(LangEnum lang)
    {
        return lang switch
        {
            LangEnum.Auto => "auto",
            LangEnum.ChineseSimplified => "zh-CHS",
            LangEnum.ChineseTraditional => "zh-CHT",
            LangEnum.Cantonese => null,
            LangEnum.English => "en",
            LangEnum.Japanese => "jp",
            LangEnum.Korean => "ko",
            LangEnum.French => "fr",
            LangEnum.Spanish => "es",
            LangEnum.Russian => "ru",
            LangEnum.German => "de",
            LangEnum.Italian => "it",
            LangEnum.Turkish => "tr",
            LangEnum.PortuguesePortugal => "pt",
            LangEnum.PortugueseBrazil => "pt",
            LangEnum.Vietnamese => null,
            LangEnum.Indonesian => "id",
            LangEnum.Thai => "th",
            LangEnum.Malay => "ms",
            LangEnum.Arabic => "ar",
            LangEnum.Hindi => "hi",
            LangEnum.MongolianCyrillic => "mn",
            LangEnum.MongolianTraditional => "mn",
            LangEnum.Khmer => "km",
            LangEnum.NorwegianBokmal => "no",
            LangEnum.NorwegianNynorsk => "no",
            LangEnum.Persian => null,
            LangEnum.Swedish => "sv",
            LangEnum.Polish => "pl",
            LangEnum.Dutch => "nl",
            LangEnum.Ukrainian => "uk",
            LangEnum.Uzbek => null,
            _ => "auto"
        };
    }

    #region Youdao V3 Auth (移植自有道翻译插件)

    /*
        添加鉴权相关参数 -
        appKey : 应用ID
        salt : 随机值
        curtime : 当前时间戳(秒)
        signType : 签名版本
        sign : 请求签名

        @param appKey    您的应用ID
        @param appSecret 您的应用密钥
        @param paramsMap 请求参数表
    */
    private static void AddAuthParams(string appKey, string appSecret, Dictionary<string, string> paramsMap)
    {
        var q = paramsMap.TryGetValue("q", out string? value) ? value : paramsMap["img"];
        var salt = Guid.NewGuid().ToString();
        var curtime = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeSeconds() + "";
        var sign = CalculateSign(appKey, appSecret, q, salt, curtime);
        paramsMap.Add("appKey", appKey);
        paramsMap.Add("salt", salt);
        paramsMap.Add("curtime", curtime);
        paramsMap.Add("signType", "v3");
        paramsMap.Add("sign", sign);
    }

    /*
        计算鉴权签名 -
        计算方式 : sign = sha256(appKey + input(q) + salt + curtime + appSecret)

        @param appKey    您的应用ID
        @param appSecret 您的应用密钥
        @param q         请求内容
        @param salt      随机值
        @param curtime   当前时间戳(秒)
        @return 鉴权签名sign
    */
    private static string CalculateSign(string appKey, string appSecret, string q, string salt, string curtime)
    {
        var strSrc = appKey + GetInput(q) + salt + curtime + appSecret;
        return Encrypt(strSrc);
    }

    private static string Encrypt(string strSrc)
    {
        var inputBytes = Encoding.UTF8.GetBytes(strSrc);
        var hashedBytes = SHA256.HashData(inputBytes);
        return BitConverter.ToString(hashedBytes).Replace("-", "").ToUpperInvariant();
    }

    private static string GetInput(string q)
    {
        if (q == null) return "";
        var len = q.Length;
        return len <= 20 ? q : q[..10] + len + q.Substring(len - 10, 10);
    }

    #endregion Youdao V3 Auth (移植自有道翻译插件)
}
