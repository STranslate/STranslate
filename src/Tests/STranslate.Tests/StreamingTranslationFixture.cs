using STranslate.Plugin;
using System.Reflection;
using System.Text.Json;
using BigModel = STranslate.Plugin.Translate.BigModel;
using OpenAI = STranslate.Plugin.Translate.OpenAI;
using ServiceProxy = STranslate.Tests.OpenAIModelDiscoveryTests.ServiceProxy;

namespace STranslate.Tests;

/// <summary>两个插件共用本地响应流，保留真实请求构造、协议解析和结果发布路径。</summary>
internal sealed class StreamingTranslationFixture : IDisposable
{
    public ITranslatePlugin Plugin { get; }

    public StreamingTranslationFixture(bool openAI, Func<IAsyncEnumerable<string>> response)
    {
        var prompt = new SharedPrompt("local", "本地测试", PromptKind.Text, [new("user", "$content")]);
        var selection = DispatchProxy.Create<IServicePromptSelection, ServiceProxy>();
        ((ServiceProxy)(object)selection).Handler = (method, _) => method.Name switch
        {
            "get_SelectedPrompt" => prompt,
            _ => throw new NotSupportedException(method.Name)
        };

        var http = DispatchProxy.Create<IHttpService, ServiceProxy>();
        ((ServiceProxy)(object)http).Handler = (method, args) => method.Name switch
        {
            nameof(IHttpService.StreamPostAsyncEnumerable) => response(),
            nameof(IHttpService.StreamPostAsync) => DeliverAsync((Action<string>)args[2]!),
            _ => throw new NotSupportedException(method.Name)
        };

        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, args) => method.Name switch
        {
            "get_HttpService" => http,
            nameof(IPluginContext.GetTranslation) => args[0],
            nameof(IPluginContext.LoadSettingStorage) when openAI => new OpenAI.Settings { ApiKey = "local" },
            nameof(IPluginContext.LoadSettingStorage) => new BigModel.Settings { ApiKey = "local.0123456789abcdef0123456789abcdef" },
            _ => throw new NotSupportedException(method.Name)
        };
        Plugin = openAI
            ? new OpenAI.Main { PromptSelection = selection }
            : new BigModel.Main { PromptSelection = selection };
        Plugin.Init(context);

        // 故意不替插件检查取消，允许测试模拟取消后仍有分片到达。
        async Task DeliverAsync(Action<string> receive)
        {
            await foreach (var line in response()) receive(line);
        }
    }

    public static string Delta(string text) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    public void Dispose() => Plugin.Dispose();
}
