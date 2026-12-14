using STranslate.Controls;
using STranslate.Converters;
using STranslate.Core;
using STranslate.Plugin;
using STranslate.Services;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace STranslate.Tests;

[Collection("WPF UI")]
public sealed class PluginIconTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("STranslate-icon-");

    private static byte[] Encode(int width = 128, int height = 128, byte blue = 42, BitmapEncoder? encoder = null)
    {
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null,
            Enumerable.Repeat(blue, width * height * 4).ToArray(), width * 4);
        encoder ??= new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private FileInfo Write(string name, byte[] data)
    {
        var file = new FileInfo(Path.Combine(_dir.FullName, name));
        File.WriteAllBytes(file.FullName, data);
        return file;
    }

    [Fact]
    public void NormalizedPathsShareFrozenPixelsAndDoNotLockFiles()
    {
        var cache = new PluginIconCache();
        var file = Write("icon.png", Encode(160, 80));
        var same = new FileInfo(Path.Combine(_dir.FullName, ".", "ICON.png"));
        var image = Assert.IsAssignableFrom<BitmapSource>(cache.Load(file, 40));
        Assert.True(image.IsFrozen);
        Assert.Equal((40, 20), (image.PixelWidth, image.PixelHeight));
        Assert.Same(image, cache.Load(same, 40));
        Assert.NotSame(image, cache.Load(file, 32));
        Assert.Equal(160, cache.Load(file, 256)!.PixelWidth);
        File.Delete(file.FullName);
        Assert.Null(cache.Load(file, 40));
        var pixels = new byte[40 * 20 * 4];
        image.CopyPixels(pixels, 160, 0);
        Assert.Equal(42, pixels[0]);
    }

    [Fact]
    public void CapacityUsesDecodedBytesAndEvictsLeastRecentlyUsed()
    {
        var cache = new PluginIconCache(2 * 32 * 32 * 4);
        var data = Encode();
        var a = Write("a.png", data);
        var b = Write("b.png", data);
        var c = Write("c.png", data);
        var first = cache.Load(a, 32);
        var second = cache.Load(b, 32);
        Assert.Same(first, cache.Load(a, 32));
        Assert.NotNull(cache.Load(c, 32));
        Assert.NotSame(cache.Load(a, 64), cache.Load(a, 64));
        Assert.Same(first, cache.Load(a, 32));
        Assert.NotSame(second, cache.Load(b, 32));
    }

    [Fact]
    public void SamePathReplacementUpdatesLiveBindingEvenWithUnchangedTimestamp()
    {
        WpfUiCollection.Run(() =>
        {
            var file = Write("selected.bmp", Encode(encoder: new BmpBitmapEncoder()));
            var service = new Service
            {
                ServiceID = "replace",
                MetaData = new PluginMetaData { PluginSettingsDirectoryPath = _dir.FullName }
            };
            BaseService.SetIcon(service, file.FullName);
            var icon = new PluginIcon { Width = 20, Height = 20 };
            icon.SetBinding(PluginIcon.FileProperty, new Binding(nameof(Service.IconPath))
            {
                Source = service,
                Converter = new ImagePathToSourceConverter()
            });
            var original = Assert.IsAssignableFrom<BitmapSource>(icon.Source);
            var path = service.IconPath;
            var otherSize = PluginIconCache.Shared.Load(new FileInfo(path), 48);
            // 无压缩 BMP 保持长度不变，复原时间戳后只能依靠显式失效识别本次替换。
            var stamp = File.GetLastWriteTimeUtc(path);
            Write("selected.bmp", Encode(blue: 99, encoder: new BmpBitmapEncoder()));
            File.SetLastWriteTimeUtc(file.FullName, stamp);
            Assert.Equal(new FileInfo(path).Length, new FileInfo(file.FullName).Length);
            BaseService.SetIcon(service, file.FullName);
            Assert.Equal(path, service.IconPath);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.NotSame(original, icon.Source);
            Assert.NotSame(otherSize, PluginIconCache.Shared.Load(new FileInfo(path), 48));
            var updated = Assert.IsAssignableFrom<BitmapSource>(icon.Source);
            var pixels = new byte[updated.PixelWidth * updated.PixelHeight * 4];
            updated.CopyPixels(pixels, updated.PixelWidth * 4, 0);
            Assert.Equal(99, pixels[0]);
            BaseService.SetIcon(service, path);
            Assert.True(File.Exists(path));
        });
    }

    [Fact]
    public void DpiAndControlSizeSelectNewPixelsAndReuseTheOriginalScale()
    {
        WpfUiCollection.Run(() =>
        {
            var icon = new PluginIcon { Width = 18, Height = 18, File = Write("dpi.png", Encode()) };
            BitmapSource At(double scale)
            {
                VisualTreeHelper.SetRootDpi(icon, new DpiScale(scale, scale));
                icon.InvalidateMeasure();
                icon.Measure(new Size(100, 100));
                icon.Arrange(new Rect(icon.DesiredSize));
                return Assert.IsAssignableFrom<BitmapSource>(icon.Source);
            }
            var original = At(1);
            Assert.Equal(18, original.PixelWidth);
            Assert.Equal(32, At(1.75).PixelWidth);
            Assert.Equal(36, At(2).PixelWidth);
            Assert.Same(original, At(1));
            icon.Width = icon.Height = 32;
            Assert.Equal(32, At(1).PixelWidth);
        });
    }

    [Fact]
    public void LocalFailuresAreNotCachedAndExternalEditsRefreshTheImage()
    {
        var cache = new PluginIconCache();
        var file = Write("edited.png", [1, 2, 3]);
        Assert.Null(cache.Load(file, 32));
        Write("edited.png", Encode(128, 64));
        var first = cache.Load(file, 32);
        Assert.NotNull(first);
        Write("edited.png", Encode(64, 128));
        File.SetLastWriteTimeUtc(file.FullName, file.LastWriteTimeUtc.AddMinutes(1));
        var next = cache.Load(file, 32);
        Assert.NotNull(next);
        Assert.NotSame(first, next);
        Assert.Equal((16, 32), (next.PixelWidth, next.PixelHeight));
    }

    [Fact]
    public async Task RemoteFailureCanRetryAndLateResponsesCannotReplaceNewerIcons()
    {
        var data = Encode();
        var response = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new PluginIconCache(download: _ => Interlocked.Increment(ref calls) switch
        {
            1 => throw new HttpRequestException(),
            2 => Task.FromResult<byte[]>([1, 2, 3]),
            3 => response.Task,
            _ => Task.FromResult(data)
        });
        const string url = "https://example.invalid/images/Test.png";
        Assert.Null(await cache.LoadRemoteAsync("file:///icon.png", 32));
        Assert.Null(await cache.LoadRemoteAsync(url, 32));
        Assert.Null(await cache.LoadRemoteAsync(url, 32));
        var old = cache.LoadRemoteAsync(url, 32);
        Assert.Same(old, cache.LoadRemoteAsync(url, 32));
        cache.Invalidate(url);
        response.SetResult(data);
        Assert.Null(await old);
        var current = await cache.LoadRemoteAsync(url, 32);
        Assert.NotNull(current);
        Assert.True(current.IsFrozen);
        Assert.Same(current, await cache.LoadRemoteAsync(url, 32));
        Assert.Equal(4, calls);
        Assert.NotSame(current, await cache.LoadRemoteAsync(url.ToLowerInvariant(), 32));
    }

    public void Dispose() => _dir.Delete(recursive: true);
}
