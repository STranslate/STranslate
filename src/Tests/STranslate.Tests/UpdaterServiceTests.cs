using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace STranslate.Tests;

public class UpdaterServiceTests
{
    [Fact]
    public async Task PrimarySucceeds_UsesPrimaryForFeedAndDownload()
    {
        var expectedFeed = CreateFeed("2.1.0");
        var primary = new FakeUpdateSource(() => Task.FromResult(expectedFeed));
        var fallback = new FakeUpdateSource(() => Task.FromResult(CreateFeed("2.0.12")));
        var fallbackCalled = false;
        var source = new FallbackUpdateSource(primary, fallback, _ => fallbackCalled = true);

        var feed = await source.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win");
        await source.DownloadReleaseEntry(NullVelopackLogger.Instance, expectedFeed.Assets[0], "app.nupkg", _ => { });

        Assert.Same(expectedFeed, feed);
        Assert.False(fallbackCalled);
        Assert.Equal(1, primary.GetFeedCalls);
        Assert.Equal(1, primary.DownloadCalls);
        Assert.Equal(0, fallback.GetFeedCalls);
        Assert.Equal(0, fallback.DownloadCalls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Response status code does not indicate success: 403 (rate limit exceeded).")]
    [InlineData(HttpStatusCode.Forbidden, "Response status code does not indicate success: 403 (Forbidden).")]
    [InlineData(HttpStatusCode.TooManyRequests, "Response status code does not indicate success: 429 (Too Many Requests).")]
    public async Task PrimaryReturns403Or429_FallsBackForFeedAndDownload(HttpStatusCode statusCode, string message)
    {
        var fallbackFeed = CreateFeed("2.1.0");
        var primary = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new HttpRequestException(message, null, statusCode)));
        var fallback = new FakeUpdateSource(() => Task.FromResult(fallbackFeed));
        Exception? capturedFallbackReason = null;
        var source = new FallbackUpdateSource(primary, fallback, ex => capturedFallbackReason = ex);

        var feed = await source.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win");
        await source.DownloadReleaseEntry(NullVelopackLogger.Instance, fallbackFeed.Assets[0], "app.nupkg", _ => { });

        Assert.Same(fallbackFeed, feed);
        Assert.NotNull(capturedFallbackReason);
        Assert.Equal(1, primary.GetFeedCalls);
        Assert.Equal(0, primary.DownloadCalls);
        Assert.Equal(1, fallback.GetFeedCalls);
        Assert.Equal(1, fallback.DownloadCalls);
    }

    [Fact]
    public async Task PrimaryReturnsServerErrorOrSocketError_DoesNotFallback()
    {
        var primary500 = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new HttpRequestException("500", null, HttpStatusCode.InternalServerError)));
        var fallback1 = new FakeUpdateSource(() => Task.FromResult(CreateFeed("2.1.0")));
        var source1 = new FallbackUpdateSource(primary500, fallback1);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            source1.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win"));
        Assert.Equal(0, fallback1.GetFeedCalls);

        var primarySocket = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new SocketException((int)SocketError.HostNotFound)));
        var fallback2 = new FakeUpdateSource(() => Task.FromResult(CreateFeed("2.1.0")));
        var source2 = new FallbackUpdateSource(primarySocket, fallback2);

        await Assert.ThrowsAsync<SocketException>(() =>
            source2.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win"));
        Assert.Equal(0, fallback2.GetFeedCalls);
    }

    [Fact]
    public async Task BothPrimaryRateLimitedAndFallbackFail_PreservesRateLimitClassification()
    {
        var primary = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new HttpRequestException("Response status code does not indicate success: 403 (rate limit exceeded).", null, HttpStatusCode.Forbidden)));
        var fallback = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new HttpRequestException("Response status code does not indicate success: 503 (Service Unavailable).", null, HttpStatusCode.ServiceUnavailable)));
        var source = new FallbackUpdateSource(primary, fallback);

        var ex = await Assert.ThrowsAsync<AggregateException>(() =>
            source.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win"));

        Assert.Equal(2, ex.InnerExceptions.Count);
        Assert.True(FallbackUpdateSource.IsRateLimitException(ex));
        Assert.True(FallbackUpdateSource.IsNetworkException(ex));
    }

    [Fact]
    public async Task FallbackCanceled_PropagatesOperationCanceledExceptionWithoutWrapping()
    {
        var primary = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new HttpRequestException("403 (rate limit exceeded)", null, HttpStatusCode.Forbidden)));
        var fallback = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new OperationCanceledException()));
        var source = new FallbackUpdateSource(primary, fallback);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            source.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win"));
    }

    [Fact]
    public void ExceptionClassification_DistinguishesRateLimitFromGenericForbiddenAndNetworkErrors()
    {
        var rateLimit403 = new HttpRequestException(
            "Response status code does not indicate success: 403 (rate limit exceeded).",
            null,
            HttpStatusCode.Forbidden);
        var rateLimit429 = new HttpRequestException(
            "Response status code does not indicate success: 429 (Too Many Requests).",
            null,
            HttpStatusCode.TooManyRequests);
        var generic403 = new HttpRequestException(
            "Response status code does not indicate success: 403 (Forbidden).",
            null,
            HttpStatusCode.Forbidden);
        var timeoutWrapper = new InvalidOperationException("wrapped", new TimeoutException());

        Assert.True(FallbackUpdateSource.ShouldFallback(rateLimit403));
        Assert.True(FallbackUpdateSource.ShouldFallback(rateLimit429));
        Assert.True(FallbackUpdateSource.ShouldFallback(generic403));

        Assert.True(FallbackUpdateSource.IsRateLimitException(rateLimit403));
        Assert.True(FallbackUpdateSource.IsRateLimitException(rateLimit429));
        Assert.False(FallbackUpdateSource.IsRateLimitException(generic403));
        Assert.False(FallbackUpdateSource.IsRateLimitException(timeoutWrapper));

        Assert.True(FallbackUpdateSource.IsNetworkException(generic403));
        Assert.True(FallbackUpdateSource.IsNetworkException(timeoutWrapper));
    }

    [Fact]
    public void ExceptionClassification_UsesGithubRateLimitResponseBodyAndHeaders()
    {
        using var bodyResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            ReasonPhrase = "Forbidden"
        };
        var bodyException = GithubApiHttpRequestException.FromResponse(
            bodyResponse,
            "{\"message\":\"API rate limit exceeded\"}");

        using var headerResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            ReasonPhrase = "Forbidden"
        };
        headerResponse.Headers.Add("X-RateLimit-Remaining", "0");
        var headerException = GithubApiHttpRequestException.FromResponse(headerResponse, string.Empty);

        using var genericResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            ReasonPhrase = "Forbidden"
        };
        var genericException = GithubApiHttpRequestException.FromResponse(
            genericResponse,
            "{\"message\":\"Resource not accessible\"}");

        Assert.True(FallbackUpdateSource.IsRateLimitException(bodyException));
        Assert.True(FallbackUpdateSource.IsRateLimitException(headerException));
        Assert.False(FallbackUpdateSource.IsRateLimitException(genericException));
    }

    [Fact]
    public void HandleManualUpdateFailure_ShowsOpenReleasesButtonOnRateLimitAndStandardToastOtherwise()
    {
        var notifications = new RecordingNotification();
        var service = new UpdaterService(NullLogger<UpdaterService>.Instance, null!, notifications);

        var rateLimitEx = new AggregateException(
            new HttpRequestException("Response status code does not indicate success: 403 (rate limit exceeded).", null, HttpStatusCode.Forbidden),
            new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));

        service.HandleManualUpdateFailure(rateLimitEx, key => key);

        Assert.Single(notifications.ButtonCalls);
        Assert.Empty(notifications.SimpleCalls);
        Assert.Equal("UpdateFailed", notifications.ButtonCalls[0].Title);
        Assert.Equal("UpdateOpenReleasesButton", notifications.ButtonCalls[0].ButtonText);
        Assert.Equal("UpdateRateLimitedMessage", notifications.ButtonCalls[0].SubTitle);
        Assert.NotNull(notifications.ButtonCalls[0].Action);

        service.HandleManualUpdateFailure(new SocketException(), key => key);

        Assert.Single(notifications.SimpleCalls);
        Assert.Equal("UpdateFailed", notifications.SimpleCalls[0].Title);
        Assert.Equal("UpdateFailedMessage", notifications.SimpleCalls[0].SubTitle);
    }

    [Fact]
    public async Task PrimaryRateLimited_ResolvesPinnedFallbackOnceAndReusesSameInstanceForDownload()
    {
        var pinnedFeed = CreateFeed("2.1.0");
        var pinnedSource = new FakeUpdateSource(() => Task.FromResult(pinnedFeed));
        var factoryCalls = 0;
        var primary = new FakeUpdateSource(() => Task.FromException<VelopackAssetFeed>(
            new HttpRequestException("Response status code does not indicate success: 403 (rate limit exceeded).", null, HttpStatusCode.Forbidden)));
        var source = new FallbackUpdateSource(primary, () =>
        {
            factoryCalls++;
            return Task.FromResult<IUpdateSource>(pinnedSource);
        });

        var feed = await source.GetReleaseFeed(NullVelopackLogger.Instance, "STranslate", "win");
        await source.DownloadReleaseEntry(NullVelopackLogger.Instance, pinnedFeed.Assets[0], "app.nupkg", _ => { });

        Assert.Same(pinnedFeed, feed);
        Assert.Equal(1, factoryCalls);
        Assert.Equal(1, pinnedSource.GetFeedCalls);
        Assert.Equal(1, pinnedSource.DownloadCalls);
    }

    [Theory]
    [InlineData("https://github.com/STranslate/STranslate/releases/tag/v2.0.12", "https://github.com/STranslate/STranslate/releases/download/v2.0.12/")]
    [InlineData("/STranslate/STranslate/releases/tag/v2.1.0", "https://github.com/STranslate/STranslate/releases/download/v2.1.0/")]
    [InlineData("https://github.com/STranslate/STranslate/releases/tag/v2.1.0-beta%2B1?ref=latest#top", "https://github.com/STranslate/STranslate/releases/download/v2.1.0-beta%2B1/")]
    public async Task ResolvePinnedLatestReleaseDownloadUrlAsync_PinsConcreteReleaseFromRedirect(string location, string expectedUrl)
    {
        using var client = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            Assert.Equal(HttpMethod.Head, req.Method);
            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(resp);
        }));

        var resolved = await FallbackUpdateSource.ResolvePinnedLatestReleaseDownloadUrlAsync(
            client,
            Constant.GithubLatestRelease,
            Constant.GithubLatestReleaseDownload);

        Assert.Equal(expectedUrl, resolved);
    }

    [Fact]
    public async Task ResolvePinnedLatestReleaseDownloadUrlAsync_RetriesWithGetOn405()
    {
        var methods = new List<HttpMethod>();
        using var client = new HttpClient(new FakeHttpMessageHandler(req =>
        {
            methods.Add(req.Method);
            if (req.Method == HttpMethod.Head)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));

            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri("https://github.com/STranslate/STranslate/releases/tag/v2.1.0");
            return Task.FromResult(resp);
        }));

        var resolved = await FallbackUpdateSource.ResolvePinnedLatestReleaseDownloadUrlAsync(
            client,
            Constant.GithubLatestRelease,
            Constant.GithubLatestReleaseDownload);

        Assert.Equal([HttpMethod.Head, HttpMethod.Get], methods);
        Assert.Equal("https://github.com/STranslate/STranslate/releases/download/v2.1.0/", resolved);
    }

    [Theory]
    [InlineData("https://github.com/STranslate/STranslate/releases")]
    [InlineData("https://github.com/STranslate/STranslate/releases/tag/")]
    [InlineData("https://github.com/STranslate/STranslate/releases/tag/v2.0.12/extra")]
    [InlineData("https://evil.example/STranslate/STranslate/releases/tag/v2.0.12")]
    [InlineData("http://github.com/STranslate/STranslate/releases/tag/v2.0.12")]
    public async Task ResolvePinnedLatestReleaseDownloadUrlAsync_FallsBackOnInvalidOrUnsafeRedirect(string location)
    {
        using var client = new HttpClient(new FakeHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri(location, UriKind.Absolute);
            return Task.FromResult(resp);
        }));

        var resolved = await FallbackUpdateSource.ResolvePinnedLatestReleaseDownloadUrlAsync(
            client,
            Constant.GithubLatestRelease,
            Constant.GithubLatestReleaseDownload);

        Assert.Equal(Constant.GithubLatestReleaseDownload, resolved);
    }

    [Fact]
    public async Task ResolvePinnedLatestReleaseDownloadUrlAsync_FallsBackOnNetworkError()
    {
        using var client = new HttpClient(new FakeHttpMessageHandler(_ =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("temporary probe failure"))));

        var resolved = await FallbackUpdateSource.ResolvePinnedLatestReleaseDownloadUrlAsync(
            client,
            Constant.GithubLatestRelease,
            Constant.GithubLatestReleaseDownload);

        Assert.Equal(Constant.GithubLatestReleaseDownload, resolved);
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private static VelopackAssetFeed CreateFeed(string version) =>
        VelopackAssetFeed.FromJson($$"""
            {
              "Assets": [
                {
                  "PackageId": "STranslate",
                  "Version": "{{version}}",
                  "Type": "Full",
                  "FileName": "STranslate-{{version}}-full.nupkg",
                  "Size": 1024
                }
              ]
            }
            """);

    private sealed class FakeUpdateSource(Func<Task<VelopackAssetFeed>> getFeed) : IUpdateSource
    {
        public int GetFeedCalls { get; private set; }
        public int DownloadCalls { get; private set; }

        public Task<VelopackAssetFeed> GetReleaseFeed(
            IVelopackLogger logger,
            string? appId,
            string channel,
            Guid? stagingId = null,
            VelopackAsset? latestLocalRelease = null)
        {
            GetFeedCalls++;
            return getFeed();
        }

        public Task DownloadReleaseEntry(
            IVelopackLogger logger,
            VelopackAsset releaseEntry,
            string localFile,
            Action<int> progress,
            CancellationToken cancelToken = default)
        {
            DownloadCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingNotification : INotification
    {
        public List<(string Title, string SubTitle)> SimpleCalls { get; } = [];
        public List<(string Title, string ButtonText, Action Action, string SubTitle)> ButtonCalls { get; } = [];

        public void Show(string title, string subTitle, string? iconPath = null) =>
            SimpleCalls.Add((title, subTitle));

        public void ShowWithButton(string title, string buttonText, Action buttonAction, string subTitle, string? iconPath = null) =>
            ButtonCalls.Add((title, buttonText, buttonAction, subTitle));
    }
}
