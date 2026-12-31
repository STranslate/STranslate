using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Net.Http;
using System.Text.Json;
using System.Web;

namespace STranslate.Tests;

/// <summary>
///     在线检测服务返回的语种代码应映射到软件支持的语种。
/// </summary>
public class LanguageDetectorCodeTests
{
    static LanguageDetectorCodeTests() =>
        Ioc.Default.ConfigureServices(new ServiceCollection()
            .AddSingleton<IHttpService>(new HttpService(new EchoClientFactory(), NullLogger<HttpService>.Instance, new Settings()))
            .BuildServiceProvider());

    [Theory]
    [InlineData(LanguageDetectorType.Baidu, "zh", LangEnum.ChineseSimplified)]
    [InlineData(LanguageDetectorType.Baidu, "ara", LangEnum.Arabic)]
    [InlineData(LanguageDetectorType.Baidu, "moc", LangEnum.MongolianCyrillic)]
    [InlineData(LanguageDetectorType.Baidu, "hkm", LangEnum.Khmer)]
    [InlineData(LanguageDetectorType.Baidu, "nor", LangEnum.NorwegianBokmal)]
    [InlineData(LanguageDetectorType.Baidu, "swe", LangEnum.Swedish)]
    [InlineData(LanguageDetectorType.Baidu, "pl", LangEnum.Polish)]
    [InlineData(LanguageDetectorType.Baidu, "nl", LangEnum.Dutch)]
    [InlineData(LanguageDetectorType.Baidu, "uzb", LangEnum.Uzbek)]
    [InlineData(LanguageDetectorType.Niutrans, "zh", LangEnum.ChineseSimplified)]
    [InlineData(LanguageDetectorType.Niutrans, "no", LangEnum.NorwegianBokmal)]
    [InlineData(LanguageDetectorType.Niutrans, "sv", LangEnum.Swedish)]
    [InlineData(LanguageDetectorType.Niutrans, "pl", LangEnum.Polish)]
    [InlineData(LanguageDetectorType.Niutrans, "nl", LangEnum.Dutch)]
    [InlineData(LanguageDetectorType.Bing, "zh-Hans", LangEnum.ChineseSimplified)]
    [InlineData(LanguageDetectorType.Bing, "sv", LangEnum.Swedish)]
    [InlineData(LanguageDetectorType.Bing, "pl", LangEnum.Polish)]
    [InlineData(LanguageDetectorType.Bing, "nl", LangEnum.Dutch)]
    [InlineData(LanguageDetectorType.Yandex, "zh", LangEnum.ChineseSimplified)]
    [InlineData(LanguageDetectorType.Yandex, "mn", LangEnum.MongolianCyrillic)]
    [InlineData(LanguageDetectorType.Yandex, "km", LangEnum.Khmer)]
    [InlineData(LanguageDetectorType.Yandex, "sv", LangEnum.Swedish)]
    [InlineData(LanguageDetectorType.Yandex, "pl", LangEnum.Polish)]
    [InlineData(LanguageDetectorType.Yandex, "nl", LangEnum.Dutch)]
    [InlineData(LanguageDetectorType.Google, "zh-CN", LangEnum.ChineseSimplified)]
    [InlineData(LanguageDetectorType.Google, "sv", LangEnum.Swedish)]
    [InlineData(LanguageDetectorType.Google, "pl", LangEnum.Polish)]
    [InlineData(LanguageDetectorType.Google, "nl", LangEnum.Dutch)]
    [InlineData(LanguageDetectorType.Microsoft, "zh-Hans", LangEnum.ChineseSimplified)]
    [InlineData(LanguageDetectorType.Microsoft, "hi", LangEnum.Hindi)]
    [InlineData(LanguageDetectorType.Microsoft, "mn-Mong", LangEnum.MongolianTraditional)]
    public async Task ServiceCodeIsMappedToSupportedLanguage(LanguageDetectorType detector, string code, LangEnum expected)
    {
        var options = new LangDetectOptions(detector, 0.8, LangEnum.English, LangEnum.ChineseSimplified, LangEnum.English);

        // 测试服务会将请求文本作为识别出的语种代码返回。
        Assert.Equal(expected, await LanguageDetector.DetectSourceLanguageAsync(code, options: options));
    }

    private sealed class EchoClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new EchoHandler());
    }

    private sealed class EchoHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = request.RequestUri.Host switch
            {
                "fanyi.baidu.com" => JsonSerializer.Serialize(new { lan = HttpUtility.ParseQueryString(body)["query"] }),
                "test.niutrans.com" => JsonSerializer.Serialize(new { language = query["src_text"] }),
                "translate.yandex.net" => JsonSerializer.Serialize(new { lang = query["text"] }),
                "translate.google.com" => JsonSerializer.Serialize(new object?[] { null, null, query["q"] }),
                "edge.microsoft.com" => JsonSerializer.Serialize(new[] { new { detectedLanguage = new { language = JsonDocument.Parse(body).RootElement[0].GetString() } } }),
                _ => JsonSerializer.Serialize(new[] { new { language = JsonDocument.Parse(body).RootElement[0].GetProperty("text").GetString() } })
            };

            return new HttpResponseMessage { Content = new StringContent(response) };
        }
    }
}
