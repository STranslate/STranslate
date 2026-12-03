using STranslate.Plugin;
using STranslate.Plugin.ModelSelection;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Web;

namespace STranslate.Tests;

public class ModelCatalogTests
{
    [Theory]
    [InlineData("OpenAI", "/v1", "/v1/chat/completions", UrlPathMatchRule.OpenAI)]
    [InlineData("Claude", "/v1", "/v1/messages", UrlPathMatchRule.OpenAI)]
    [InlineData("BigModel", "/api/paas/v4", "/api/paas/v4/chat/completions", UrlPathMatchRule.ChatGLM)]
    [InlineData("OpenRouter", "/api/v1", "/api/v1/chat/completions", UrlPathMatchRule.OpenRouter)]
    [InlineData("Ollama", "/api", "/api/chat", UrlPathMatchRule.Strict)]
    public async Task DiscoveryAndInferenceUseTheSameGatewayBase(string provider, string basePath, string operation, UrlPathMatchRule rule)
    {
        const string gateway = "https://gateway.example:8443/project";
        var address = gateway + basePath + "/?tenant=one";
        var http = Fake((_, url, _, _, _) =>
        {
            var endpoint = new Uri(url);
            Assert.Equal("gateway.example:8443", endpoint.Authority);
            Assert.Equal("/project" + basePath + (provider == "Ollama" ? "/tags" : "/models"), endpoint.AbsolutePath);
            Assert.Equal("one", HttpUtility.ParseQueryString(endpoint.Query)["tenant"]);
            return Task.FromResult(provider == "Ollama" ? """{"models":[]}""" : """{"data":[]}""");
        });
        await ModelCatalogs.Get(provider)(http, new(address), default);
        Assert.Equal(gateway + operation + "?tenant=one", UrlHelper.BuildFinalUrl(address, operation, rule));
        var forced = gateway + basePath + "?tenant=one";
        Assert.Equal(forced, UrlHelper.BuildFinalUrl(forced + "# ", operation, rule));
    }

    [Theory]
    [InlineData("Kimi", "https://api.moonshot.cn/v1/models")]
    [InlineData("DeepSeek", "https://api.deepseek.com/models")]
    [InlineData("BigModel", "https://open.bigmodel.cn/api/paas/v4/models")]
    [InlineData("SiliconFlow", "https://api.siliconflow.cn/v1/models?sub_type=chat")]
    [InlineData("OpenAI", "https://api.openai.com/v1/models")]
    public async Task CompatibleCatalogUsesProviderRouteAndFiltersExplicitCapabilities(string provider, string url)
    {
        var http = Fake((_, address, options, _, _) =>
        {
            Assert.Equal(url, address);
            Assert.Equal("Bearer test", options?.Headers?["Authorization"]);
            return Task.FromResult("""{"data":[{"id":"no-vision","input_modalities":["text"]},{"id":"unknown"},{"id":"vision","input_modalities":["image"],"output_modalities":["text"]}]}""");
        });
        Assert.Equal([new("unknown", true), new ModelChoice("vision")],
            await ModelCatalogs.Get(provider)(http, new(apiKey: "test", requireVision: true), default));
    }

    [Theory]
    [InlineData("Kimi", """{"data":[{"id":"vision","supports_image_in":true},{"id":"text","supports_image_in":false},{"id":"unknown"}]}""")]
    [InlineData("Claude", """{"data":[{"id":"vision","capabilities":{"image_input":{"supported":true}}},{"id":"text","capabilities":{"image_input":{"supported":false}}},{"id":"unknown"}]}""")]
    public async Task NativeVisionFlagsDistinguishKnownAndUnknownModels(string provider, string response)
    {
        var http = Fake((_, _, _, _, _) => Task.FromResult(response));
        var choices = await ModelCatalogs.Get(provider)(http, new(requireVision: true), default);
        Assert.Equal([new ModelChoice("unknown", true), new("vision")], choices.OrderBy(item => item.Id, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("key", "/prefix/api/v1/models/user")]
    [InlineData("", "/prefix/api/v1/models")]
    public async Task OpenRouterUsesConfiguredOriginAndAccount(string key, string path)
    {
        var http = Fake((_, address, options, _, _) =>
        {
            var uri = new Uri(address);
            Assert.Equal("proxy.example:8443", uri.Authority);
            Assert.Equal(path, uri.AbsolutePath);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal("text", query["output_modalities"]);
            Assert.Equal("tenant1", query["route"]);
            Assert.Equal(key.Length > 0, options?.Headers?.ContainsKey("Authorization"));
            return Task.FromResult("""{"data":[{"id":"vendor/model:free"},{"id":"image","architecture":{"input_modalities":["image"],"output_modalities":["image"]}}]}""");
        });
        var models = await ModelCatalogs.OpenRouter(http, new("https://proxy.example:8443/prefix/api/v1/chat/completions?route=tenant1#", key), default);
        Assert.Equal(new ModelChoice("vendor/model:free"), Assert.Single(models));
    }

    [Theory]
    [InlineData("Claude")]
    [InlineData("Gemini")]
    [InlineData("QwenMt")]
    public async Task CatalogPaginatesUsingNativeSchema(string provider)
    {
        var calls = 0;
        var http = Fake((_, address, options, _, _) =>
        {
            calls++;
            var uri = new Uri(address);
            var query = HttpUtility.ParseQueryString(uri.Query);
            string json;
            if (provider == "Claude")
            {
                Assert.Equal("/v1/models", uri.AbsolutePath);
                Assert.Equal("key", options?.Headers?["x-api-key"]);
                Assert.Equal("2023-06-01", options?.Headers?["anthropic-version"]);
                Assert.Equal(calls == 1 ? null : "a/b", query["after_id"]);
                json = calls == 1 ? """{"data":[{"id":"a/b"}],"has_more":true,"last_id":"a/b"}""" : """{"data":[{"id":"next"}],"has_more":false}""";
            }
            else if (provider == "Gemini")
            {
                Assert.Equal("/v1beta/models", uri.AbsolutePath);
                Assert.Equal("key", options?.Headers?["x-goog-api-key"]);
                Assert.Null(query["key"]);
                Assert.Equal(calls == 1 ? null : "a+b", query["pageToken"]);
                json = calls == 1 ? """{"models":[{"name":"models/a","supportedGenerationMethods":["generateContent"]},{"name":"models/embed","supportedGenerationMethods":["embedContent"]}],"nextPageToken":"a+b"}""" : """{"models":[{"name":"models/next","supportedGenerationMethods":["generateContent"]}]}""";
            }
            else
            {
                Assert.Equal("/api/v1/models", uri.AbsolutePath);
                Assert.Equal("Bearer key", options?.Headers?["Authorization"]);
                Assert.Equal(calls.ToString(), query["page_no"]);
                json = calls == 1 ? """{"output":{"total":3,"page_no":1,"models":[{"model":"qwen-mt-plus"},{"model":"unrelated"}]}}""" : """{"output":{"total":3,"page_no":2,"models":[{"model":"qwen-mt-next","inference_metadata":{"response_modality":["Text"]}}]}}""";
            }
            return Task.FromResult(json);
        });
        var result = await ModelCatalogs.Get(provider)(http, new(apiKey: "key"), default);
        Assert.Equal(2, calls);
        Assert.Equal(2, result.Count);
        Assert.EndsWith("next", result[1].Id);
    }

    [Fact]
    public async Task GeminiProxyPreservesRouteAndEscapesKey()
    {
        var http = Fake((_, url, _, _, _) =>
        {
            var uri = new Uri(url);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal("/tenant/v1beta/models", uri.AbsolutePath);
            Assert.Equal("a+b&c", query["key"]);
            Assert.Equal("1", query["route"]);
            Assert.Null(query["alt"]);
            return Task.FromResult("""{"models":[{"name":"models/custom","supportedGenerationMethods":["generateContent"]}]}""");
        });
        var models = await ModelCatalogs.Gemini(http, new("https://proxy.test/tenant/v1beta/models/old:generateContent?route=1&alt=sse#", "a+b&c", true), default);
        Assert.Equal(new ModelChoice("custom", true), Assert.Single(models));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OllamaFiltersCapabilitiesAndPreservesTags(bool vision)
    {
        var http = Fake((_, url, options, body, _) =>
        {
            Assert.Null(options?.Headers);
            if (new Uri(url).AbsolutePath.EndsWith("/tags"))
                return Task.FromResult("""{"models":[{"name":"text:v2"},{"model":"vision:v1"},{"name":"legacy"},{"model":"embed"}]}""");
            var id = JsonSerializer.SerializeToNode(body)!["model"]!.GetValue<string>();
            return id switch
            {
                "text:v2" => Task.FromResult("""{"capabilities":["completion"]}"""),
                "vision:v1" => Task.FromResult("""{"capabilities":["vision","completion"]}"""),
                "embed" => Task.FromResult("""{"capabilities":["embedding"]}"""),
                _ => Task.FromException<string>(new HttpRequestException())
            };
        });
        var models = await ModelCatalogs.Ollama(http, new(requireVision: vision), default);
        Assert.Contains(new("vision:v1"), models);
        Assert.Contains(new("legacy", vision), models);
        Assert.Equal(!vision, models.Any(m => m.Id == "text:v2"));
        Assert.DoesNotContain(models, m => m.Id == "embed");
    }

    [Theory]
    [InlineData("Ollama")]
    [InlineData("Gemini")]
    public async Task CancellationStopsDetailsOrSubsequentPages(string provider)
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var http = Fake(async (_, url, _, _, token) =>
        {
            if (url.EndsWith("/tags")) return """{"models":[{"name":"a"}]}""";
            if (provider == "Gemini" && !url.Contains("pageToken")) return """{"models":[],"nextPageToken":"next"}""";
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        var fetch = ModelCatalogs.Get(provider)(http, new(), cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
    }

    [Fact]
    public async Task ExternalProviderCanRefreshAndReopenWithOnlyCommittedHistory()
    {
        var context = DispatchProxy.Create<IPluginContext, OpenAIModelDiscoveryTests.ServiceProxy>();
        var http = Fake((_, _, _, _, _) => throw new InvalidOperationException());
        ((OpenAIModelDiscoveryTests.ServiceProxy)(object)context).Handler = (method, args) =>
            method.Name == "get_HttpService" ? http : args[0];
        var savedId = "manual";
        var history = new List<string> { savedId };
        var calls = 0;
        ModelCatalogProvider provider = (service, request, token) =>
        {
            Assert.Same(http, service);
            Assert.True(request.RequireVision);
            token.ThrowIfCancellationRequested();
            calls++;
            return Task.FromResult<IReadOnlyList<ModelChoice>>([new("private/vision", true), new("ephemeral")]);
        };
        using (var picker = new ModelPicker(context, provider, () => new(requireVision: true), savedId, history, id => savedId = id))
        {
            await picker.RefreshModelsCommand.ExecuteAsync(null);
            Assert.Equal(new ModelChoice("private/vision", true), picker.Models.Single(x => x.Id == "private/vision"));
            picker.CommitModel("private/vision");
            picker.DeleteModelCommand.Execute(picker.Models.Single(x => x.Id == "manual"));
        }

        var restoredHistory = JsonSerializer.Deserialize<List<string>>(JsonSerializer.Serialize(history))!;
        using var reopened = new ModelPicker(context, provider, () => new(), savedId, restoredHistory, id => savedId = id);
        Assert.Equal(1, calls);
        Assert.Equal("private/vision", reopened.Model);
        Assert.Equal("private/vision", Assert.Single(reopened.Models).Id);
    }

    [Theory]
    [InlineData("Url")]
    [InlineData("ApiKey")]
    public async Task SettingsPickerCancelsOnSourceChangeAndUnsubscribesOnDispose(string property)
    {
        var source = new SettingsNotifications();
        var context = DispatchProxy.Create<IPluginContext, OpenAIModelDiscoveryTests.ServiceProxy>();
        var http = Fake((_, _, _, _, _) => throw new InvalidOperationException());
        ((OpenAIModelDiscoveryTests.ServiceProxy)(object)context).Handler = (method, args) =>
            method.Name == "get_HttpService" ? http : args[0];
        CancellationToken active = default;
        var pending = new TaskCompletionSource<IReadOnlyList<ModelChoice>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var picker = ModelPicker.ForSettings(source, context, (_, _, token) =>
        {
            active = token;
            return pending.Task;
        }, () => new(), "manual", ["manual"], _ => { });

        var fetching = picker.RefreshModelsCommand.ExecuteAsync(null);
        source.Notify("Temperature");
        Assert.False(active.IsCancellationRequested);
        source.Notify(property);
        Assert.True(active.IsCancellationRequested);
        pending.SetResult([new("obsolete")]);
        await fetching;
        Assert.Equal("manual", Assert.Single(picker.Models).Id);

        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fetching = picker.RefreshModelsCommand.ExecuteAsync(null);
        picker.Dispose();
        Assert.True(active.IsCancellationRequested);
        Assert.False(source.HasListeners);
        pending.SetResult([]);
        await fetching;
    }

    private sealed class SettingsNotifications : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        internal bool HasListeners => PropertyChanged is not null;
        internal void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
    }

    private static IHttpService Fake(Func<string, string, Options?, object?, CancellationToken, Task<string>> handler)
    {
        var http = DispatchProxy.Create<IHttpService, OpenAIModelDiscoveryTests.ServiceProxy>();
        ((OpenAIModelDiscoveryTests.ServiceProxy)(object)http).Handler = (method, args) =>
            handler(method.Name, (string)args[0]!, (Options?)args[^2], method.Name == "PostAsync" ? args[1] : null, (CancellationToken)args[^1]!);
        return http;
    }
}
