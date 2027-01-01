using STranslate.Plugin;
using STranslate.Plugin.Translate.MicrosoftBuiltIn;
using System.Reflection;
using System.Text.Json;
using ServiceProxy = STranslate.Tests.OpenAIModelDiscoveryTests.ServiceProxy;

namespace STranslate.Tests;

/// <summary>
///     Edge 方案应直接调用无需 Token 的接口。
/// </summary>
public class MicrosoftBuiltInTranslateTests
{
    [Theory]
    [InlineData(LangEnum.German, "https://edge.microsoft.com/translate/translatetext?to=zh-Hans&from=de")]
    [InlineData(LangEnum.Auto, "https://edge.microsoft.com/translate/translatetext?to=zh-Hans")]
    public async Task EdgeModeTranslatesWithoutToken(LangEnum source, string expectedUrl)
    {
        var requests = new List<(string Url, string Body)>();
        var http = DispatchProxy.Create<IHttpService, ServiceProxy>();
        ((ServiceProxy)(object)http).Handler = (method, args) =>
        {
            Assert.Equal(nameof(IHttpService.PostAsync), method.Name);
            requests.Add(((string)args[0]!, JsonSerializer.Serialize(args[1])));
            return Task.FromResult("""[{"translations":[{"text":"你好","to":"zh-Hans"}]}]""");
        };
        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, _) => method.Name switch
        {
            "get_HttpService" => http,
            nameof(IPluginContext.LoadSettingStorage) => new Settings { RequestMode = RequestMode.EdgeToken },
            _ => throw new NotSupportedException(method.Name)
        };
        using var plugin = new Main();
        plugin.Init(context);
        var result = new TranslateResult();

        await plugin.TranslateAsync(new TranslateRequest("Hallo", source, LangEnum.ChineseSimplified), result);

        Assert.True(result.IsSuccess);
        Assert.Equal("你好", result.Text);
        Assert.Equal((expectedUrl, """["Hallo"]"""), Assert.Single(requests));
    }
}
