using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace STranslate.Plugin.ModelSelection;

internal static class GeminiCatalog
{
    internal static async Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request, CancellationToken token)
    {
        var url = request.Url ?? "https://generativelanguage.googleapis.com";
        var endpoint = GeminiEndpoint.ListEndpoint(url);
        if (endpoint is null) return [];
        var page = new UriBuilder(endpoint);
        var query = HttpUtility.ParseQueryString(page.Query);
        query.Remove("pageToken");
        var choices = new List<ModelChoice>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            page.Query = query.ToString();
            var (address, options) = GeminiEndpoint.Authorize(page, request.ApiKey ?? string.Empty, false);
            if (request.Headers is not null)
            {
                options ??= new Options();
                options.Headers ??= new(StringComparer.OrdinalIgnoreCase);
                foreach (var header in request.Headers) options.Headers.TryAdd(header.Key, header.Value);
            }
            var json = await http.GetAsync(address, options, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var result = JsonNode.Parse(json);
            foreach (var row in ModelJson.Array(result, "models").OfType<JsonObject>())
            {
                if (ModelJson.Supports(row["supportedGenerationMethods"], "generateContent") != true ||
                    ModelJson.Text(row["name"]) is not { } name || !name.StartsWith("models/", StringComparison.Ordinal) || name.Length == 7) continue;
                var image = ModelJson.Supports(row["inputModalities"], "image");
                var text = ModelJson.Supports(row["outputModalities"], "text");
                if ((!request.RequireVision || image != false) && text != false)
                    choices.Add(new(name[7..], request.RequireVision && (image is null || text is null)));
            }
            if (ModelJson.Text(result?["nextPageToken"]) is not { } next) return choices;
            if (!cursors.Add(next)) throw new JsonException("模型目录返回了重复的分页游标。");
            query["pageToken"] = next;
        }
    }
}
