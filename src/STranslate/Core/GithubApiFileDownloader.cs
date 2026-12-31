using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using Velopack.Sources;

namespace STranslate.Core;

/// <summary>
/// 为 GitHub API 的文本请求保留限流响应体和响应头信息。
/// </summary>
internal sealed class GithubApiFileDownloader : HttpClientFileDownloader
{
    public override async Task<string> DownloadString(
        string url,
        IDictionary<string, string>? headers,
        double timeout)
    {
        try
        {
            return await DownloadStringCore(url, headers, timeout);
        }
        catch (Exception firstException)
        {
            try
            {
                return await DownloadStringCore(url.ToLowerInvariant(), headers, timeout);
            }
            catch
            {
                ExceptionDispatchInfo.Capture(firstException).Throw();
                throw;
            }
        }
    }

    private async Task<string> DownloadStringCore(
        string url,
        IDictionary<string, string>? headers,
        double timeout)
    {
        using var client = CreateHttpClient(headers, timeout);
        using var response = await client.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
            throw GithubApiHttpRequestException.FromResponse(response, body);

        return body;
    }
}

internal sealed class GithubApiHttpRequestException : HttpRequestException
{
    private GithubApiHttpRequestException(
        string message,
        HttpStatusCode statusCode,
        bool isRateLimited)
        : base(message, null, statusCode)
    {
        IsRateLimited = isRateLimited;
    }

    internal bool IsRateLimited { get; }

    internal static GithubApiHttpRequestException FromResponse(
        HttpResponseMessage response,
        string body)
    {
        var isRateLimited = response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.Forbidden &&
            (ContainsRateLimitHint(body) || HasZeroRateLimitRemaining(response));
        var message = $"Response status code does not indicate success: {(int)response.StatusCode} ({response.ReasonPhrase}).";
        return new GithubApiHttpRequestException(message, response.StatusCode, isRateLimited);
    }

    private static bool HasZeroRateLimitRemaining(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var values))
            return false;

        return values.Any(value => int.TryParse(value, out var remaining) && remaining <= 0);
    }

    private static bool ContainsRateLimitHint(string? message) =>
        !string.IsNullOrEmpty(message) &&
        (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("ratelimit", StringComparison.OrdinalIgnoreCase));
}
