using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Web;

namespace STranslate.Plugin.ModelSelection;

internal static class CompatibleCatalog
{
    internal enum Protocol { Standard, OpenAI, Kimi, SiliconFlow }

    internal static async Task<IReadOnlyList<ModelChoice>> FetchAsync(IHttpService http, ModelCatalogRequest request,
        string defaultAddress, string basePath, CancellationToken token, Protocol protocol = Protocol.Standard)
    {
        token.ThrowIfCancellationRequested();
        var url = request.Url ?? defaultAddress;
        var uri = ModelEndpoint.Resolve(url, basePath, "/chat/completions", "/models")
            ?? ModelEndpoint.Resolve(url, basePath, "/responses", "/models");
        if (uri is null) return [];
        if (protocol == Protocol.SiliconFlow)
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            query["sub_type"] = "chat";
            uri = new UriBuilder(uri) { Query = query.ToString() }.Uri;
        }
        var options = request.CreateOptions();
        string response;
        try
        {
            response = await http.GetAsync(uri.AbsoluteUri, options, token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (protocol == Protocol.OpenAI && new Uri(url.Trim()).AbsolutePath == "/" &&
            ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            token.ThrowIfCancellationRequested();
            var root = new UriBuilder(uri) { Path = "/models" };
            response = await http.GetAsync(root.Uri.AbsoluteUri, options, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        var choices = new SortedDictionary<string, ModelChoice>(StringComparer.Ordinal);
        foreach (var item in ModelJson.Array(JsonNode.Parse(response), "data").OfType<JsonObject>())
        {
            token.ThrowIfCancellationRequested();
            var imageInput = ModelJson.Boolean(item["supports_image_in"]);
            var choice = ModelJson.ChatModel(item, request.RequireVision, imageInput, protocol == Protocol.Kimi ? true : null);
            if (choice is not null) choices.TryAdd(choice.Id, choice);
        }
        return [.. choices.Values];
    }
}
