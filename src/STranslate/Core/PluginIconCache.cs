using CommunityToolkit.Mvvm.DependencyInjection;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace STranslate.Core;

/// <summary>按实际解码字节数淘汰最久未使用的图标。缓存只持有冻结后的像素，不保留文件流或下载缓冲区。</summary>
internal sealed class PluginIconCache(long capacity = 4 * 1024 * 1024, Func<Uri, Task<byte[]>>? download = null)
{
    internal static PluginIconCache Shared { get; } = new();

    private readonly record struct Key(string Location, int Pixels, long Modified = 0, long Length = 0);
    private sealed record Entry(Key Key, BitmapSource Image, long Bytes);

    private readonly object _gate = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recent = [];
    private readonly Dictionary<Key, Task<BitmapSource?>> _pending = [];
    private long _bytes;

    internal static FileInfo? FileAt(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return new FileInfo(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    internal BitmapSource? Load(FileInfo? file, int pixels)
    {
        if (file == null || pixels <= 0) return null;
        try
        {
            file.Refresh();
            if (!file.Exists) return null;
            var key = new Key(file.FullName.ToUpperInvariant(), pixels, file.LastWriteTimeUtc.Ticks, file.Length);
            lock (_gate)
            {
                if (Find(key) is { } cached) return cached;
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return Add(key, Decode(stream, pixels));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or FormatException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    internal Task<BitmapSource?> LoadRemoteAsync(string? url, int pixels)
    {
        if (pixels <= 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return Task.FromResult<BitmapSource?>(null);

        var key = new Key(uri.AbsoluteUri, pixels);
        lock (_gate)
        {
            if (Find(key) is { } cached) return Task.FromResult<BitmapSource?>(cached);
            if (_pending.TryGetValue(key, out var pending)) return pending;

            // 同规格的并发请求共用下载。升级时移除挂起项，旧响应不能重新写入缓存。
            var completion = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add(key, completion.Task);
            _ = Task.Run(async () =>
            {
                BitmapSource? image = null;
                try
                {
                    var data = await (download ?? DownloadAsync)(uri).ConfigureAwait(false);
                    using var stream = new MemoryStream(data, writable: false);
                    image = Decode(stream, pixels);
                }
                catch (Exception)
                {
                    // 市场条目仍可使用，失败结果不缓存，下一次请求可以重试。
                }
                lock (_gate)
                {
                    if (_pending.GetValueOrDefault(key) != completion.Task) image = null;
                    else
                    {
                        _pending.Remove(key);
                        if (image != null) Add(key, image);
                    }
                }
                completion.SetResult(image);
            });
            return completion.Task;
        }
    }

    private static async Task<byte[]> DownloadAsync(Uri uri)
    {
        using var client = Ioc.Default.GetRequiredService<IHttpClientFactory>().CreateClient(Constant.HttpClientName);
        client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
        return await client.GetByteArrayAsync(uri).ConfigureAwait(false);
    }

    internal void Invalidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var location = Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri : FileAt(path)?.FullName.ToUpperInvariant();
        if (location == null) return;
        lock (_gate)
        {
            foreach (var key in _entries.Keys.Where(k => k.Location == location).ToArray())
                Remove(_entries[key]);
            foreach (var key in _pending.Keys.Where(k => k.Location == location).ToArray())
                _pending.Remove(key);
        }
    }

    private BitmapSource? Find(Key key)
    {
        if (!_entries.TryGetValue(key, out var node)) return null;
        _recent.Remove(node);
        _recent.AddFirst(node);
        return node.Value.Image;
    }

    private BitmapSource Add(Key key, BitmapSource image)
    {
        var bytes = (long)image.PixelWidth * image.PixelHeight * 4;
        if (bytes > capacity) return image;
        while (_bytes + bytes > capacity && _recent.Last is { } last) Remove(last);
        _entries.Add(key, _recent.AddFirst(new Entry(key, image, bytes)));
        _bytes += bytes;
        return image;
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _recent.Remove(node);
        _entries.Remove(node.Value.Key);
        _bytes -= node.Value.Bytes;
    }

    private static BitmapSource Decode(Stream stream, int pixels)
    {
        // 只读尺寸，按长边等比解码，避免拉伸非方形图标或放大小图。
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        stream.Position = 0;
        var decoded = new BitmapImage();
        decoded.BeginInit();
        decoded.CacheOption = BitmapCacheOption.OnLoad;
        decoded.StreamSource = stream;
        if (width >= height) decoded.DecodePixelWidth = Math.Min(width, pixels);
        else decoded.DecodePixelHeight = Math.Min(height, pixels);
        decoded.EndInit();

        var converted = new FormatConvertedBitmap(decoded, PixelFormats.Pbgra32, null, 0);
        var stride = checked(converted.PixelWidth * 4);
        var buffer = new byte[checked(stride * converted.PixelHeight)];
        converted.CopyPixels(buffer, stride, 0);
        var result = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96,
            PixelFormats.Pbgra32, null, buffer, stride);
        result.Freeze();
        return result;
    }
}
