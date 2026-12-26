using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace STranslate.Tests;

public class GoogleOcrUploadTests
{
    private const int ChunkSize = 48 * 1024;
    private const int FourMiB = GoogleOcrFixture.FourMiB;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] ErrorImage = "local OCR image data"u8.ToArray();
    private static readonly string EncodedImage = Convert.ToBase64String(ErrorImage);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(ChunkSize - 1, false)]
    [InlineData(ChunkSize, false)]
    [InlineData(ChunkSize + 1, false)]
    [InlineData(ChunkSize + 2, false)]
    [InlineData(FourMiB, false)]
    [InlineData(FourMiB, true)]
    public async Task ReceiverRecoversExactImageAndPluginReadsWordAnnotations(int length, bool useProxy)
    {
        var image = length == FourMiB ? GoogleOcrFixture.CreateFourMiBImage() : new byte[length];
        if (length != FourMiB)
            new Random(63).NextBytes(image);
        const string response = """
            {"responses":[{"textAnnotations":[
              {"description":"整图文本"},
              {"description":"单词","boundingPoly":{"vertices":[{"x":1,"y":2},{"x":6,"y":2},{"x":6,"y":4},{"x":1,"y":4}]}}
            ]}]}
            """;

        var result = await ExchangeAsync(image, response, useProxy: useProxy);

        Assert.True(result.IsSuccess);
        var word = Assert.Single(result.OcrContents);
        Assert.Equal("单词", word.Text);
        Assert.Equal(4, word.BoxPoints.Count);
        Assert.Equal((6f, 4f), (word.BoxPoints[2].X, word.BoxPoints[2].Y));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApiErrorPreservesCodeWithoutEchoingKeyOrImage(bool perImage)
    {
        var error = new { error = new { code = 7, message = $"{GoogleOcrFixture.ApiKey} {EncodedImage}" } };
        var response = perImage ? JsonSerializer.Serialize(new { responses = new[] { error } }) : JsonSerializer.Serialize(error);

        var result = await ExchangeAsync(ErrorImage, response);

        Assert.False(result.IsSuccess);
        Assert.Contains("7", result.ErrorMessage);
        Assert.DoesNotContain(GoogleOcrFixture.ApiKey, result.ErrorMessage);
        Assert.DoesNotContain(EncodedImage, result.ErrorMessage);
    }

    [Fact]
    public async Task HttpErrorPreservesStatusWithoutEchoingKeyOrImage()
    {
        var response = JsonSerializer.Serialize(new { message = $"{GoogleOcrFixture.ApiKey} {EncodedImage}" });
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            ExchangeAsync(ErrorImage, response, HttpStatusCode.Forbidden));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
        Assert.DoesNotContain(GoogleOcrFixture.ApiKey, exception.ToString());
        Assert.DoesNotContain(EncodedImage, exception.ToString());
    }

    [Fact]
    public async Task CancellationAfterUploadStartsDoesNotWaitForResponse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4096;
        listener.Start();
        using var plugin = CreatePlugin(listener, false);
        using var cancel = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(Timeout);
        var upload = plugin.RecognizeAsync(new OcrRequest(new byte[FourMiB], LangEnum.Auto), cancel.Token);
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        // 收到请求头和部分图片后停止读取，保持连接打开且不返回响应。
        await client.GetStream().ReadExactlyAsync(new byte[4096], deadline.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload.WaitAsync(Timeout));
    }

    private static async Task<OcrResult> ExchangeAsync(byte[] image, string response,
        HttpStatusCode status = HttpStatusCode.OK, bool useProxy = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var plugin = CreatePlugin(listener, useProxy);
        using var deadline = new CancellationTokenSource(Timeout);
        var token = deadline.Token;
        var upload = plugin.RecognizeAsync(new OcrRequest(image, LangEnum.Auto), token);
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false);
        var target = useProxy ? $"http://{listener.LocalEndpoint}" : "";
        var path = $"/v1/images:annotate?key={Uri.EscapeDataString(GoogleOcrFixture.ApiKey)}";
        Assert.Equal($"POST {target}{path} HTTP/1.1", await reader.ReadLineAsync(token));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            var parts = line.Split(':', 2);
            headers.Add(parts[0], parts[1].Trim());
        }
        Assert.Equal("application/json", headers["Content-Type"]);
        Assert.DoesNotContain("Transfer-Encoding", headers.Keys);
        var body = new char[int.Parse(headers["Content-Length"])];
        Assert.Equal(body.Length, await reader.ReadBlockAsync(body, token));
        using var json = JsonDocument.Parse(body.AsMemory());
        var request = Assert.Single(json.RootElement.GetProperty("requests").EnumerateArray());
        var feature = Assert.Single(request.GetProperty("features").EnumerateArray());
        Assert.Equal("TEXT_DETECTION", feature.GetProperty("type").GetString());
        Assert.Equal(image, request.GetProperty("image").GetProperty("content").GetBytesFromBase64());

        var reply = $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\n" +
                    $"Content-Length: {Encoding.UTF8.GetByteCount(response)}\r\nConnection: close\r\n\r\n{response}";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), token);
        return await upload;
    }

    private static IOcrPlugin CreatePlugin(TcpListener listener, bool useProxy)
    {
        var settings = new Settings();
        settings.Proxy.IsEnabled = useProxy;
        settings.Proxy.ProxyType = ProxyType.Http;
        settings.Proxy.ProxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        settings.Proxy.UseProxyForLocalAddresses = true;
        settings.Proxy.BypassList = "";
        var http = new HttpService(new ClientFactory(settings.Proxy), NullLogger<HttpService>.Instance, settings);
        return GoogleOcrFixture.CreatePlugin(http, $"http://{listener.LocalEndpoint}/");
    }

    private sealed class ClientFactory(ProxySettings settings) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(Constant.HttpClientName, name);
            return new HttpClient(new SocketsHttpHandler
            {
                UseProxy = settings.IsEnabled,
                Proxy = ProxyHelper.CreateWebProxy(settings)
            });
        }
    }
}
