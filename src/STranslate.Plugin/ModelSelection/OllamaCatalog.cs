using System.Text.Json;
using System.Text.Json.Nodes;

namespace STranslate.Plugin.ModelSelection;

internal static class OllamaCatalog
{
    internal static async Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request, CancellationToken token)
    {
        var url = request.Url ?? "http://localhost:11434";
        var tags = ModelEndpoint.Resolve(url, "/api", "/chat", "/tags");
        var show = ModelEndpoint.Resolve(url, "/api", "/chat", "/show");
        if (tags is null || show is null) return [];
        var options = request.CreateOptions();
        var json = await http.GetAsync(tags.AbsoluteUri, options, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var ids = ModelJson.Array(JsonNode.Parse(json), "models").OfType<JsonObject>()
            .Select(item => ModelJson.Text(item["model"]) ?? ModelJson.Text(item["name"]))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var choices = new ModelChoice?[ids.Length];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token };
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length), parallel, async (index, ct) =>
        {
            var id = ids[index];
            try
            {
                var details = await http.PostAsync(show.AbsoluteUri, new { model = id }, options, ct).ConfigureAwait(false);
                var capabilities = JsonNode.Parse(details)?["capabilities"];
                var completion = ModelJson.Supports(capabilities, "completion");
                var vision = ModelJson.Supports(capabilities, "vision");
                if (completion != false && (!request.RequireVision || vision != false))
                    choices[index] = new(id, request.RequireVision && (vision is null || completion is null));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // 旧服务与部分代理仅提供标签列表。
                choices[index] = new(id, request.RequireVision);
            }
        }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return choices.OfType<ModelChoice>().ToArray();
    }
}
