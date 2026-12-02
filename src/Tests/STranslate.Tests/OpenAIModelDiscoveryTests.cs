using STranslate.Plugin;
using STranslate.Plugin.Translate.OpenAI;
using STranslate.Plugin.Translate.OpenAI.ViewModel;
using System.Net;
using System.Net.Http;
using System.Reflection;

namespace STranslate.Tests;

public class OpenAIModelDiscoveryTests
{
    [Theory]
    [InlineData("https://gateway.test/api/v1", "https://gateway.test/api/v1/models")]
    [InlineData("https://gateway.test:8443/team/v1/chat/completions?version=2#", "https://gateway.test:8443/team/v1/models?version=2")]
    [InlineData("https://gateway.test/team/responses/", "https://gateway.test/team/models")]
    public async Task DiscoveryPreservesRouteAndReadsModelIds(string url, string expected)
    {
        var http = Http((requested, options, _) =>
        {
            Assert.Equal(expected, requested);
            Assert.Equal("Bearer test-key", options.Headers!["Authorization"]);
            return Task.FromResult("""{"data":[{"id":"vendor/model"},{"id":"vendor/model"},{"id":"other"},{"id":null},{}]}""");
        });
        var ids = await OpenAIProtocol.GetModelsAsync(http, url, OpenAIApiMode.Responses, "test-key", default);
        Assert.Equal(["other", "vendor/model"], ids);
    }

    [Theory]
    [InlineData("https://gateway.test/custom#")]
    [InlineData("https://gateway.test/v1#")]
    [InlineData("invalid")]
    public async Task OpaqueEndpointsKeepManualModelEntry(string url)
    {
        var http = Http((_, _, _) => throw new InvalidOperationException("不应发出请求"));
        Assert.Empty(await OpenAIProtocol.GetModelsAsync(http, url, OpenAIApiMode.ChatCompletions, "", default));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task BareHostRetriesOnlyForUnsupportedRoutes(HttpStatusCode failure, bool shouldRetry)
    {
        var urls = new List<string>();
        var http = Http((url, options, _) =>
        {
            urls.Add(url);
            Assert.Null(options.Headers);
            if (urls.Count == 1) throw new HttpRequestException(null, null, failure);
            return Task.FromResult("""{"data":[]}""");
        });
        var fetch = OpenAIProtocol.GetModelsAsync(http, "https://gateway.test/", OpenAIApiMode.ChatCompletions, "", default);
        if (shouldRetry)
        {
            await fetch;
            Assert.Equal(["https://gateway.test/v1/models", "https://gateway.test/models"], urls);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => fetch);
            Assert.Equal(["https://gateway.test/v1/models"], urls);
        }
    }

    [Fact]
    public async Task RefreshKeepsSelectionAndHistoryAndReplacesOnlyRemoteChoices()
    {
        var settings = new Settings { Models = ["manual"], Model = "manual" };
        var replies = new Queue<string>([
            """{"data":[{"id":"shared"},{"id":"Shared"},{"id":"shared"},{"id":"old"},{"id":"selected"}]}""",
            "invalid",
            """{"data":[{"id":"new"}]}"""
        ]);
        using var vm = ViewModel(settings, Http((_, _, _) => Task.FromResult(replies.Dequeue())));

        vm.CommitModel("shared");
        Assert.Equal(3, replies.Count);
        Assert.Equal(["manual", "shared"], vm.Models);
        await vm.RefreshModelsCommand.ExecuteAsync(null);
        Assert.Equal(["Shared", "old", "selected", "shared", "manual"], vm.Models);
        Assert.Equal(["manual", "shared"], settings.Models);
        Assert.Equal("shared", vm.Model);
        vm.CommitModel("selected");

        await vm.RefreshModelsCommand.ExecuteAsync(null);
        Assert.Contains("old", vm.Models);
        await vm.RefreshModelsCommand.ExecuteAsync(null);
        Assert.Equal(["new", "manual", "shared", "selected"], vm.Models);
        Assert.Equal("selected", settings.Model);
        Assert.Equal(["manual", "shared", "selected"], settings.Models);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelKeepsModelsAndAllowsRetryBeforeTheOldRequestFinishes(bool lateFailure)
    {
        var oldReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new Queue<Task<string>>([
            Task.FromResult("""{"data":[{"id":"previous"}]}"""), oldReply.Task, retryReply.Task
        ]);
        var tokens = new List<CancellationToken>();
        var settings = new Settings { Models = ["manual"], Model = "manual" };
        using var vm = ViewModel(settings, Http((_, _, token) =>
        {
            tokens.Add(token);
            return replies.Dequeue();
        }));

        var refresh = vm.RefreshModelsCommand;
        var cancel = vm.RefreshModelsCancelCommand;
        await refresh.ExecuteAsync(null);
        var previousStatus = vm.ModelListStatus;
        Assert.False(cancel.CanExecute(null));

        var oldFetch = refresh.ExecuteAsync(null);
        Assert.True(cancel.CanExecute(null));
        cancel.Execute(null);
        Assert.True(tokens[1].IsCancellationRequested);
        Assert.False(cancel.CanExecute(null));
        Assert.True(refresh.CanExecute(null));
        Assert.False(oldFetch.IsCompleted);
        Assert.Equal(["previous", "manual"], vm.Models);
        Assert.Equal(previousStatus, vm.ModelListStatus);

        var retry = refresh.ExecuteAsync(null);
        if (lateFailure)
            oldReply.SetException(new HttpRequestException(null, null, HttpStatusCode.NotFound));
        else
            oldReply.SetResult("""{"data":[{"id":"obsolete"}]}""");
        await oldFetch;
        Assert.True(cancel.CanExecute(null));
        Assert.False(tokens[2].IsCancellationRequested);
        Assert.Equal(3, tokens.Count);
        Assert.Equal(["previous", "manual"], vm.Models);
        Assert.Equal(previousStatus, vm.ModelListStatus);

        retryReply.SetResult("""{"data":[{"id":"current"}]}""");
        await retry;
        Assert.False(cancel.CanExecute(null));
        Assert.Equal(["current", "manual"], vm.Models);
        Assert.Equal("manual", settings.Model);
        Assert.Equal(["manual"], settings.Models);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedCredentialsOrUrlIgnoreAnOlderResponse(bool changeKey)
    {
        var oldReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new List<CancellationToken>();
        var http = Http((_, _, token) =>
        {
            tokens.Add(token);
            return tokens.Count == 1 ? oldReply.Task : Task.FromResult("""{"data":[{"id":"current"}]}""");
        });
        using var vm = ViewModel(new Settings(), http);
        var oldFetch = vm.RefreshModelsCommand.ExecuteAsync(null);
        if (changeKey) vm.ApiKey = "second-key";
        else vm.Url = "https://second.test/v1";
        Assert.True(tokens[0].IsCancellationRequested);
        Assert.Single(tokens);
        await vm.RefreshModelsCommand.ExecuteAsync(null);
        oldReply.SetResult("""{"data":[{"id":"obsolete"}]}""");
        await oldFetch;
        Assert.Contains("current", vm.Models);
        Assert.DoesNotContain("obsolete", vm.Models);
    }

    private static SettingsViewModel ViewModel(Settings settings, IHttpService http)
    {
        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, args) => method.Name switch
        {
            "get_HttpService" => http,
            "GetTranslation" => args[0],
            "SaveSettingStorage" => null,
            _ => throw new NotSupportedException(method.Name)
        };
        return new SettingsViewModel(context, settings, new Main());
    }

    private static IHttpService Http(Func<string, Options, CancellationToken, Task<string>> get)
    {
        var http = DispatchProxy.Create<IHttpService, ServiceProxy>();
        ((ServiceProxy)(object)http).Handler = (method, args) => method.Name == "GetAsync"
            ? get((string)args[0]!, (Options)args[1]!, (CancellationToken)args[2]!)
            : throw new NotSupportedException(method.Name);
        return http;
    }

    public class ServiceProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args!);
    }
}
