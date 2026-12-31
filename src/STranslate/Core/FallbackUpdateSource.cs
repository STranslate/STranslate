using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace STranslate.Core;

/// <summary>
/// 包装主/备更新源：当 GitHub Releases API 返回 HTTP 403/429（常见于共享出口 IP 匿名限流）时，
/// 自动回退到无需 API 配额的 GitHub release 下载目录（优先锁定到当前 latest 对应的具体 tag）。
/// </summary>
internal sealed class FallbackUpdateSource : IUpdateSource
{
    private const string ReleaseTagPathMarker = "/releases/tag/";
    private readonly IUpdateSource _primary;
    private readonly Func<Task<IUpdateSource>> _fallbackFactory;
    private readonly Action<Exception>? _onFallback;
    private volatile IUpdateSource _activeSource;

    public FallbackUpdateSource(
        IUpdateSource primary,
        IUpdateSource fallback,
        Action<Exception>? onFallback = null)
        : this(primary, () => Task.FromResult(fallback), onFallback)
    {
    }

    public FallbackUpdateSource(
        IUpdateSource primary,
        Func<Task<IUpdateSource>> fallbackFactory,
        Action<Exception>? onFallback = null)
    {
        _primary = primary;
        _fallbackFactory = fallbackFactory;
        _onFallback = onFallback;
        _activeSource = primary;
    }

    public async Task<VelopackAssetFeed> GetReleaseFeed(
        IVelopackLogger logger,
        string? appId,
        string channel,
        Guid? stagingId = null,
        VelopackAsset? latestLocalRelease = null)
    {
        try
        {
            var feed = await _primary.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);
            _activeSource = _primary;
            return feed;
        }
        catch (Exception ex) when (ShouldFallback(ex))
        {
            _onFallback?.Invoke(ex);
            try
            {
                var fallbackSource = await _fallbackFactory();
                var fallbackFeed = await fallbackSource.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);
                _activeSource = fallbackSource;
                return fallbackFeed;
            }
            catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException)
            {
                // 同时保留主源限流异常与回退源异常，便于上层给出准确日志与用户提示。
                throw new AggregateException(
                    "Primary GitHub API update source returned HTTP 403/429 and the fallback release feed also failed.",
                    ex,
                    fallbackEx);
            }
        }
    }

    public Task DownloadReleaseEntry(
        IVelopackLogger logger,
        VelopackAsset releaseEntry,
        string localFile,
        Action<int> progress,
        CancellationToken cancelToken = default) =>
        _activeSource.DownloadReleaseEntry(logger, releaseEntry, localFile, progress, cancelToken);

    /// <summary>
    /// 通过无 API 配额限制的 <c>/releases/latest</c> 重定向解析具体 release tag，
    /// 返回固定版本的 <c>/releases/download/&lt;tag&gt;/</c> 基址，避免在确认弹窗期间 latest 变化导致下载 404。
    /// </summary>
    internal static async Task<string> ResolvePinnedLatestReleaseDownloadUrlAsync(
        HttpClient httpClient,
        string latestReleaseUrl,
        string fallbackDownloadUrl,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(latestReleaseUrl, UriKind.Absolute, out var latestUri))
            return fallbackDownloadUrl;

        try
        {
            using var headRequest = new HttpRequestMessage(HttpMethod.Head, latestUri);
            using var headResponse = await httpClient.SendAsync(
                headRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            var response = headResponse;
            HttpResponseMessage? getResponse = null;
            try
            {
                if (headResponse.StatusCode == HttpStatusCode.MethodNotAllowed)
                {
                    using var getRequest = new HttpRequestMessage(HttpMethod.Get, latestUri);
                    getResponse = await httpClient.SendAsync(
                        getRequest,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    response = getResponse;
                }

                var statusCode = (int)response.StatusCode;
                if (statusCode is >= 300 and < 400 &&
                    TryBuildPinnedDownloadUrl(latestUri, response.Headers.Location, out var pinnedFromRedirect))
                {
                    return pinnedFromRedirect;
                }

                if (response.IsSuccessStatusCode &&
                    TryBuildPinnedDownloadUrl(latestUri, response.RequestMessage?.RequestUri, out var pinnedFromFinalUri))
                {
                    return pinnedFromFinalUri;
                }
            }
            finally
            {
                getResponse?.Dispose();
            }

            logger?.LogDebug(
                "Could not resolve concrete release tag from {LatestUrl}; using {FallbackUrl}.",
                latestReleaseUrl,
                fallbackDownloadUrl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Failed to resolve concrete release tag from {LatestUrl}; falling back to {FallbackUrl}.",
                latestReleaseUrl,
                fallbackDownloadUrl);
        }

        return fallbackDownloadUrl;
    }

    internal static bool TryBuildPinnedDownloadUrl(Uri baseUri, Uri? location, out string downloadUrl)
    {
        downloadUrl = string.Empty;
        if (location == null)
            return false;

        Uri resolved;
        try
        {
            resolved = location.IsAbsoluteUri ? location : new Uri(baseUri, location);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (!string.Equals(resolved.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(resolved.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            resolved.Port != baseUri.Port)
        {
            return false;
        }

        var path = resolved.AbsolutePath;
        var markerIndex = path.IndexOf(ReleaseTagPathMarker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
            return false;

        var prefix = path[..markerIndex];
        var tag = path[(markerIndex + ReleaseTagPathMarker.Length)..].TrimEnd('/');
        if (string.IsNullOrEmpty(tag) || tag.Contains('/'))
            return false;

        var candidate = $"{resolved.GetLeftPart(UriPartial.Authority)}{prefix}/releases/download/{tag}/";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out _))
            return false;

        downloadUrl = candidate;
        return true;
    }

    internal static bool ShouldFallback(Exception exception) =>
        MatchesException(exception, static ex =>
            ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } ||
            ex is WebException { Response: HttpWebResponse { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } });

    internal static bool IsRateLimitException(Exception exception) =>
        MatchesException(exception, static ex => ex switch
        {
            GithubApiHttpRequestException { IsRateLimited: true } => true,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => true,
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden } httpEx =>
                ContainsRateLimitHint(httpEx.Message),
            WebException { Response: HttpWebResponse { StatusCode: HttpStatusCode.TooManyRequests } } => true,
            WebException { Response: HttpWebResponse { StatusCode: HttpStatusCode.Forbidden } } webEx =>
                ContainsRateLimitHint(webEx.Message),
            _ => false
        });

    internal static bool IsNetworkException(Exception exception) =>
        MatchesException(exception, static ex =>
            ex is HttpRequestException or WebException or SocketException or TimeoutException);

    private static bool ContainsRateLimitHint(string? message) =>
        !string.IsNullOrEmpty(message) &&
        (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("ratelimit", StringComparison.OrdinalIgnoreCase));

    private static bool MatchesException(Exception? exception, Func<Exception, bool> predicate)
    {
        if (exception == null)
            return false;

        if (predicate(exception))
            return true;

        if (exception is AggregateException aggregateException)
        {
            foreach (var inner in aggregateException.InnerExceptions)
            {
                if (MatchesException(inner, predicate))
                    return true;
            }
        }

        return MatchesException(exception.InnerException, predicate);
    }
}
