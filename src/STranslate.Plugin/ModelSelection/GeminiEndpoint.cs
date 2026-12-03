using System.Web;

namespace STranslate.Plugin.ModelSelection;

internal static class GeminiEndpoint
{
    internal static Uri? ListEndpoint(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        var (directory, known) = GetDirectory(uri, url!.TrimEnd().EndsWith('#'));
        return known ? new UriBuilder(uri) { Path = directory, Fragment = "" }.Uri : null;
    }

    private static (string Path, bool Known) GetDirectory(Uri uri, bool forced)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        var segment = path.LastIndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (segment >= 0 && (path.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)))
            return (path[..(segment + "/models".Length)], true);
        if (forced) return (path, false);
        if (path.Length == 0) return ("/v1beta/models", true);
        if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase)) return (path, true);
        if (path.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return (path + "/models", true);
        return (path, false);
    }

    internal static (string Url, Options? Options) Authorize(UriBuilder endpoint, string key, bool stream)
    {
        var query = HttpUtility.ParseQueryString(endpoint.Query);
        query.Remove("alt");
        if (stream) query["alt"] = "sse";
        Options? options = null;
        if (endpoint.Scheme == Uri.UriSchemeHttps && endpoint.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
        {
            query.Remove("key");
            options = new Options { Headers = new() { ["x-goog-api-key"] = key } };
        }
        else if (!string.IsNullOrWhiteSpace(key)) query["key"] = key;
        endpoint.Query = query.ToString();
        endpoint.Fragment = string.Empty;
        return (endpoint.Uri.AbsoluteUri, options);
    }
}
