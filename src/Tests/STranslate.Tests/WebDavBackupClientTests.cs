using STranslate.Services;
using System.Net.Http;
using WebDav;

namespace STranslate.Tests;

public class WebDavBackupClientTests
{
    [Fact]
    public async Task DownloadCanBeCancelledWhileWaitingForResponseHeaders()
    {
        using var handler = new WaitingForHeadersHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var client = new WebDavBackupClient(new WebDavClient(http), "/backups/");
        using var cancellation = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(5);

        var download = client.DownloadToTempAsync("backup.zip", cancellation.Token);
        await handler.Started.Task.WaitAsync(timeout);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(timeout));
    }

    private sealed class WaitingForHeadersHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
