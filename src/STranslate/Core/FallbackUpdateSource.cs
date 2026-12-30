using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace STranslate.Core;

/// <summary>
/// 包装主/备更新源：当 GitHub Releases API 返回 HTTP 403/429（常见于共享出口 IP 匿名限流）时，
/// 自动回退到无需 API 配额的 GitHub latest release 下载目录。
/// </summary>
internal sealed class FallbackUpdateSource(
    IUpdateSource primary,
    IUpdateSource fallback,
    Action<Exception>? onFallback = null) : IUpdateSource
{
    private readonly IUpdateSource _primary = primary;
    private readonly IUpdateSource _fallback = fallback;
    private readonly Action<Exception>? _onFallback = onFallback;
    private volatile IUpdateSource _activeSource = primary;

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
                var fallbackFeed = await _fallback.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);
                _activeSource = _fallback;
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

    internal static bool ShouldFallback(Exception exception) =>
        MatchesException(exception, static ex =>
            ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } ||
            ex is WebException { Response: HttpWebResponse { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } });

    internal static bool IsRateLimitException(Exception exception) =>
        MatchesException(exception, static ex => ex switch
        {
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
