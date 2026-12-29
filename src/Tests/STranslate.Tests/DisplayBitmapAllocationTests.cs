using STranslate.Core;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Xunit.Abstractions;

namespace STranslate.Tests;

// 将同一文件复制到上版源码，Release 单独运行本类并启用详细控制台输出。
public class DisplayBitmapAllocationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    public void MeasureFrozenDisplayAfterReleasingOriginal(int width, int height)
    {
        var method = typeof(Utilities).GetMethod("ToDisplayBitmapSource", [typeof(Bitmap), typeof(ImageFormat)]);
        Func<Bitmap, ImageFormat, BitmapSource> convert = method is null
            ? Utilities.ToBitmapImage
            : method.CreateDelegate<Func<Bitmap, ImageFormat, BitmapSource>>();
        var format = ImageFormat.Bmp;
        using (var warmup = new Bitmap(8, 8, PixelFormat.Format32bppArgb))
            _ = convert(warmup, format);

        // 仅计入同步转换的托管分配，不包含源图、校验或 WPF 持有的原生像素。
        BitmapSource display;
        long allocated;
        using (var source = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        {
            source.SetPixel(0, 0, Color.Red);
            source.SetPixel(width - 1, height - 1, Color.Blue);
            var before = GC.GetAllocatedBytesForCurrentThread();
            display = convert(source, format);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.True(display.IsFrozen);
        Assert.Equal(width, display.PixelWidth);
        Assert.Equal(height, display.PixelHeight);
        var pixel = new byte[4];
        display.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, pixel.Length, 0);
        Assert.Equal(new byte[] { 0, 0, 255 }, pixel[..3]);
        display.CopyPixels(new Int32Rect(width - 1, height - 1, 1, 1), pixel, pixel.Length, 0);
        Assert.Equal(new byte[] { 255, 0, 0 }, pixel[..3]);

        // 旧流虽已关闭，仍可直接检查其底层数组。区分有效 BMP 长度与数组实际容量。
        var encodedBytes = 0;
        var retainedBytes = 0;
        if (method is null)
        {
            var image = Assert.IsType<BitmapImage>(display);
            var stream = Assert.IsType<MemoryStream>(image.StreamSource);
            Assert.True(stream.TryGetBuffer(out var buffer));
            encodedBytes = buffer.Count;
            retainedBytes = buffer.Array!.Length;
            Assert.True(encodedBytes >= width * height * 4);
        }
        else
        {
            Assert.IsNotType<BitmapImage>(display);
            Assert.True(allocated < width * height * 4, "显示转换分配了至少一整幅图大小的托管内存。");
        }

        output.WriteLine($"DISPLAY61 size={width}x{height} type={display.GetType().Name} " +
            $"encodedBytes={encodedBytes} retainedBytes={retainedBytes} allocatedBytes={allocated}");
    }
}
