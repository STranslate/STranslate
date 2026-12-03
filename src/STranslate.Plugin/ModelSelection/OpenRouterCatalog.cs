using System.Text.Json.Nodes;
using System.Web;

namespace STranslate.Plugin.ModelSelection;

internal static class OpenRouterCatalog
{
    internal static async Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request, CancellationToken token)
    {
        var url = request.Url ?? "https://openrouter.ai";
        var authenticated = !string.IsNullOrWhiteSpace(request.ApiKey);
        var endpoint = ModelEndpoint.Resolve(url, "/api/v1", "/chat/completions", authenticated ? "/models/user" : "/models");
        if (endpoint is null) return [];
        var query = HttpUtility.ParseQueryString(endpoint.Query);
        query["output_modalities"] = "text";
        var page = new UriBuilder(endpoint) { Query = query.ToString() };
        var options = request.CreateOptions();
        options.Headers ??= new();
        options.Headers.TryAdd("HTTP-Referer", "https://stranslate.zggsong.com");
        options.Headers.TryAdd("X-Title", "STranslate");
        var json = await http.GetAsync(page.Uri.AbsoluteUri, options, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var models = new List<ModelChoice>();
        foreach (var item in ModelJson.Array(JsonNode.Parse(json), "data").OfType<JsonObject>())
        {
            if (ModelJson.ChatModel(item, request.RequireVision, textOutput: true) is { } choice)
                models.Add(choice);
        }
        return models;
    }
}
