using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace STranslate.Plugin.ModelSelection;

internal static class ClaudeCatalog
{
    internal static async Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request, CancellationToken token)
    {
        var url = request.Url ?? "https://api.anthropic.com";
        var endpoint = ModelEndpoint.Resolve(url, "/v1", "/messages", "/models");
        if (endpoint is null) return [];
        var options = request.CreateOptions(bearer: false);
        options.Headers ??= new();
        options.Headers.TryAdd("x-api-key", request.ApiKey?.Trim() ?? string.Empty);
        options.Headers.TryAdd("anthropic-version", "2023-06-01");
        var page = new UriBuilder(endpoint);
        var query = HttpUtility.ParseQueryString(page.Query);
        var choices = new List<ModelChoice>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var json = await http.GetAsync(page.Uri.AbsoluteUri, options, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var result = JsonNode.Parse(json);
            foreach (var item in ModelJson.Array(result, "data").OfType<JsonObject>())
            {
                var image = ModelJson.Boolean(item["capabilities"]?["image_input"]?["supported"]);
                if (ModelJson.ChatModel(item, request.RequireVision, image, textOutput: true) is { } choice)
                    choices.Add(choice);
            }
            if (result?["has_more"]?.GetValue<bool>() != true) return choices;
            if (ModelJson.Text(result["last_id"]) is not { } next || !cursors.Add(next))
                throw new JsonException("模型目录返回了无效的分页游标。");
            query["after_id"] = next;
            page.Query = query.ToString();
        }
    }
}
