using System.Text.Json;
using System.Text.Json.Nodes;

namespace STranslate.Plugin.ModelSelection;

internal static class QwenMtCatalog
{
    internal static async Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request, CancellationToken token)
    {
        var url = request.Url ?? "https://dashscope.aliyuncs.com";
        if (request.RequireVision) return [];
        var endpoint = ModelEndpoint.Resolve(url, "/api/v1", "/models", "/models");
        if (endpoint is null) return [];
        var options = request.CreateOptions();
        var query = System.Web.HttpUtility.ParseQueryString(endpoint.Query);
        query["name"] = "qwen-mt";
        const int pageSize = 100;
        var choices = new List<ModelChoice>();
        var received = 0;
        for (int page = 1; ; page++)
        {
            token.ThrowIfCancellationRequested();
            query["page_no"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
            query["page_size"] = pageSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pageUrl = new UriBuilder(endpoint) { Query = query.ToString() };
            var json = await http.GetAsync(pageUrl.Uri.AbsoluteUri, options, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var output = JsonNode.Parse(json)?["output"];
            var rows = ModelJson.Array(output, "models");
            var total = output?["total"]?.GetValue<int>() ?? throw new JsonException("目录缺少总数。");
            if (output?["page_no"]?.GetValue<int>() is int actual && actual != page)
                throw new JsonException("返回的页码与请求不符。");
            foreach (var row in rows.OfType<JsonObject>())
            {
                if (ModelJson.Text(row["model"]) is not { } id || !id.StartsWith("qwen-mt-", StringComparison.Ordinal)) continue;
                var metadata = row["inference_metadata"] as JsonObject;
                if (ModelJson.Supports(metadata?["request_modality"], "text") == false ||
                    ModelJson.Supports(metadata?["response_modality"], "text") == false) continue;
                choices.Add(new(id));
            }
            received += rows.Count;
            if (received >= total) return choices;
            if (rows.Count == 0) throw new JsonException("模型目录提前结束。");
        }
    }
}
