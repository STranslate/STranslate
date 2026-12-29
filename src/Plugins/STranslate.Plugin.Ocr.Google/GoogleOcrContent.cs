using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace STranslate.Plugin.Ocr.Google;

internal sealed class GoogleOcrContent : HttpContent
{
    // 每个完整块按 3 字节对齐，编码后恰好 64 KiB，只有尾块可能产生填充。
    private const int ChunkSize = 48 * 1024;
    private static readonly byte[] Prefix = """
        {"requests":[{"features":[{"type":"TEXT_DETECTION"}],"image":{"content":"
        """u8.ToArray();
    private static readonly byte[] Suffix = """
        "}}]}
        """u8.ToArray();

    private readonly ReadOnlyMemory<byte> _imageData;

    public GoogleOcrContent(byte[] imageData)
    {
        _imageData = imageData;
        Headers.ContentType = new MediaTypeHeaderValue("application/json");
    }

    protected override bool TryComputeLength(out long length)
    {
        length = Prefix.Length + (_imageData.Length + 2L) / 3 * 4 + Suffix.Length;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await stream.WriteAsync(Prefix, cancellationToken).ConfigureAwait(false);

        var remaining = _imageData;
        var buffer = ArrayPool<byte>.Shared.Rent(Base64.GetMaxEncodedToUtf8Length(ChunkSize));
        try
        {
            while (!remaining.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(remaining.Length, ChunkSize);
                if (Base64.EncodeToUtf8(remaining.Span[..count], buffer, out _, out var written) != OperationStatus.Done)
                    throw new InvalidOperationException("图片 Base64 编码失败");

                await stream.WriteAsync(buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                remaining = remaining[count..];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await stream.WriteAsync(Suffix, cancellationToken).ConfigureAwait(false);
    }
}
