using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using Xunit.Abstractions;

namespace STranslate.Tests;

// 在各版本单独运行本类，用同一接收端比较完整请求构造和发送的托管分配。
public class GoogleOcrAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task MeasureFourMiBImageUpload()
    {
        var bytes = GoogleOcrFixture.CreateFourMiBImage();
        var request = new OcrRequest(bytes, LangEnum.English);
        using var sink = new UploadSink();
        var service = new HttpService(sink, NullLogger<HttpService>.Instance, new Settings());
        using var plugin = GoogleOcrFixture.CreatePlugin(service);
        await plugin.RecognizeAsync(request);

        var thread = Environment.CurrentManagedThreadId;
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        await plugin.RecognizeAsync(request);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = Stopwatch.GetElapsedTime(start);

        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.True(sink.Length > (bytes.Length + 2L) / 3 * 4);
        if (!sink.UsesStringContent)
            Assert.True(allocated < bytes.Length, "上传不应再分配整份 Base64 或 JSON 字符串");
        output.WriteLine($"UPLOAD63 input={bytes.Length} content={sink.Length} string={sink.UsesStringContent} bytes={allocated} ms={elapsed.TotalMilliseconds:F3}");
    }

    // 直接消费 HttpContent，避免接收端缓存、JSON 解析和网络调度干扰发送端分配测量。
    private sealed class UploadSink : HttpMessageHandler, IHttpClientFactory
    {
        public long? Length { get; private set; }
        public bool UsesStringContent { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content!;
            Length = content.Headers.ContentLength;
            UsesStringContent = content is StringContent;
            await content.CopyToAsync(Stream.Null, cancellationToken);
            return new HttpResponseMessage { Content = new StringContent("""{"responses":[{}]}""") };
        }
    }
}
