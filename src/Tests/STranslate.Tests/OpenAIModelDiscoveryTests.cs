using STranslate.Plugin;
using STranslate.Plugin.Translate.OpenAI;
using STranslate.Plugin.ModelSelection;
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
        var choices = await ModelCatalogs.OpenAI(http, new(url, "test-key"), default);
        var ids = choices.Select(choice => choice.Id);
        Assert.Equal(["other", "vendor/model"], ids);
    }

    [Theory]
    [InlineData("https://gateway.test/custom#")]
    [InlineData("https://gateway.test/v1#")]
    [InlineData("invalid")]
    public async Task OpaqueEndpointsKeepManualModelEntry(string url)
    {
        var http = Http((_, _, _) => throw new InvalidOperationException("不应发出请求"));
        Assert.Empty(await ModelCatalogs.OpenAI(http, new(url), default));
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
        var fetch = ModelCatalogs.OpenAI(http, new("https://gateway.test/"), default);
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
        Assert.Equal(["manual", "shared"], vm.Models.Select(choice => choice.Id));
        await vm.RefreshModelsCommand.ExecuteAsync(null);
        Assert.Equal(["Shared", "old", "selected", "shared", "manual"], vm.Models.Select(choice => choice.Id));
        Assert.Equal(["manual", "shared"], settings.Models);
        Assert.Equal("shared", vm.Model);
        vm.CommitModel("selected");

        await vm.RefreshModelsCommand.ExecuteAsync(null);
        Assert.Contains("old", vm.Models.Select(choice => choice.Id));
        await vm.RefreshModelsCommand.ExecuteAsync(null);
        Assert.Equal(["new", "manual", "shared", "selected"], vm.Models.Select(choice => choice.Id));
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
        Assert.Equal(["previous", "manual"], vm.Models.Select(choice => choice.Id));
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
        Assert.Equal(["previous", "manual"], vm.Models.Select(choice => choice.Id));
        Assert.Equal(previousStatus, vm.ModelListStatus);

        retryReply.SetResult("""{"data":[{"id":"current"}]}""");
        await retry;
        Assert.False(cancel.CanExecute(null));
        Assert.Equal(["current", "manual"], vm.Models.Select(choice => choice.Id));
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
        var settings = new Settings();
        using var vm = ViewModel(settings, http);
        var oldFetch = vm.RefreshModelsCommand.ExecuteAsync(null);
        if (changeKey) settings.ApiKey = "second-key";
        else settings.Url = "https://second.test/v1";
        vm.ResetSource();
        Assert.True(tokens[0].IsCancellationRequested);
        Assert.Single(tokens);
        await vm.RefreshModelsCommand.ExecuteAsync(null);
        oldReply.SetResult("""{"data":[{"id":"obsolete"}]}""");
        await oldFetch;
        Assert.Contains("current", vm.Models.Select(choice => choice.Id));
        Assert.DoesNotContain("obsolete", vm.Models.Select(choice => choice.Id));
    }

    [Fact]
    public async Task OnlineModelsTrackLocalSavesAndSurviveLocalDeletion()
    {
        var settings = new Settings { Models = ["Shared", "manual"], Model = "manual" };
        using var picker = ViewModel(settings, Http((_, _, _) =>
            Task.FromResult("""{"data":[{"id":"Shared"},{"id":"shared"},{"id":"cloud"},{"id":"cloud"}]}""")));
        await picker.RefreshModelsCommand.ExecuteAsync(null);
        ModelChoice Row(string id) => picker.Models.Single(item => item.Id == id);

        Assert.Contains("Shared", picker.SavedModelIds);
        Assert.Contains("manual", picker.SavedModelIds);
        Assert.DoesNotContain("shared", picker.SavedModelIds);
        Assert.False(picker.DeleteModelCommand.CanExecute(Row("cloud")));
        picker.DeleteModelCommand.Execute(Row("cloud"));
        Assert.DoesNotContain("cloud", picker.SavedModelIds);
        Assert.Equal(["Shared", "manual"], settings.Models);

        var rows = picker.Models;
        picker.CommitModel("cloud");
        Assert.Same(rows, picker.Models);
        Assert.Contains("cloud", picker.SavedModelIds);
        Assert.True(picker.DeleteModelCommand.CanExecute(Row("cloud")));
        Assert.Equal(["Shared", "manual", "cloud"], settings.Models);
        picker.DeleteModelCommand.Execute(Row("cloud"));
        Assert.Same(rows, picker.Models);
        Assert.DoesNotContain("cloud", picker.SavedModelIds);
        Assert.Equal("Shared", settings.Model);
        Assert.Equal(["Shared", "manual"], settings.Models);

        picker.DeleteModelCommand.Execute(Row("manual"));
        Assert.DoesNotContain(picker.Models, item => item.Id == "manual");
        await picker.RefreshModelsCommand.ExecuteAsync(null);
        Assert.False(picker.DeleteModelCommand.CanExecute(Row("cloud")));
        Assert.True(picker.DeleteModelCommand.CanExecute(Row("Shared")));
    }

    [Fact]
    public async Task LegacyCurrentModelIsSavedEvenWhenMissingFromHistory()
    {
        var settings = new Settings { Model = "legacy", Models = [] };
        using var picker = ViewModel(settings, Http((_, _, _) => Task.FromResult("""{"data":[{"id":"legacy"}]}""")));
        await picker.RefreshModelsCommand.ExecuteAsync(null);
        var current = Assert.Single(picker.Models);
        Assert.True(picker.DeleteModelCommand.CanExecute(current));
        Assert.Empty(settings.Models);
        picker.DeleteModelCommand.Execute(current);
        Assert.Empty(settings.Model);
        Assert.False(picker.DeleteModelCommand.CanExecute(Assert.Single(picker.Models)));
    }

    [Fact]
    public async Task DeletingTheCurrentModelOnlyFallsBackToCommittedHistory()
    {
        var settings = new Settings { Models = ["first", "second"], Model = "second" };
        using var picker = ViewModel(settings, Http((_, _, _) => Task.FromResult("""{"data":[{"id":"remote"}]}""")));
        await picker.RefreshModelsCommand.ExecuteAsync(null);

        picker.DeleteModelCommand.Execute(picker.Models.Single(item => item.Id == "second"));
        Assert.Equal("first", settings.Model);
        picker.DeleteModelCommand.Execute(picker.Models.Single(item => item.Id == "first"));
        Assert.Empty(settings.Model);
        Assert.Empty(settings.Models);
        Assert.Equal("remote", Assert.Single(picker.Models).Id);
    }

    private static ModelPicker ViewModel(Settings settings, IHttpService http)
    {
        var context = DispatchProxy.Create<IPluginContext, ServiceProxy>();
        ((ServiceProxy)(object)context).Handler = (method, args) => method.Name switch
        {
            "get_HttpService" => http,
            "GetTranslation" => args[0],
            "SaveSettingStorage" => null,
            _ => throw new NotSupportedException(method.Name)
        };
        return new ModelPicker(context, ModelCatalogs.OpenAI, () => new(settings.Url, settings.ApiKey),
            settings.Model, settings.Models, id => settings.Model = id);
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
