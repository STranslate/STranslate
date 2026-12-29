using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class DisplayBitmapSourceTests
{
    [Theory]
    [InlineData(3, 2)]
    [InlineData(320, 180)]
    public void RequestContainsExactlyTheEncodedBytes(int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        bitmap.SetPixel(0, 0, Color.Red);
        foreach (var format in new[] { ImageFormat.Bmp, ImageFormat.Png, ImageFormat.Jpeg })
        {
            using var expected = new MemoryStream();
            bitmap.Save(expected, format);
            Assert.Equal(expected.ToArray(), Utilities.ToBytes(bitmap, format));
        }
    }

    [Theory]
    [InlineData(PixelFormat.Format24bppRgb)]
    [InlineData(PixelFormat.Format32bppRgb)]
    [InlineData(PixelFormat.Format32bppArgb)]
    [InlineData(PixelFormat.Format32bppPArgb)]
    public void BmpPreservesDpiAndPixelsAfterOriginalIsModifiedAndDisposed(PixelFormat format)
    {
        var alpha = Image.IsAlphaPixelFormat(format);
        Color[] colors =
        [
            Color.Red, Color.Green, Color.Blue,
            alpha ? Color.FromArgb(128, 255, 0, 0) : Color.Yellow,
            alpha ? Color.FromArgb(0, 0, 0, 0) : Color.Black, Color.White
        ];
        BitmapSource display;
        using (var bitmap = new Bitmap(3, 2, format))
        {
            // 24 位的 3 像素行含填充字节，不能按连续 9 字节寻址下一行。
            bitmap.SetResolution(144, 120);
            for (var i = 0; i < colors.Length; i++)
                bitmap.SetPixel(i % 3, i / 3, colors[i]);
            display = Utilities.ToDisplayBitmapSource(bitmap, ImageFormat.Bmp);
            bitmap.SetPixel(0, 0, Color.Black);
        }

        Assert.True(display.IsFrozen);
        Assert.Equal(3, display.PixelWidth);
        Assert.Equal(2, display.PixelHeight);
        Assert.Equal(144, display.DpiX, 2);
        Assert.Equal(120, display.DpiY, 2);
        var expected = colors.Select(color => color.ToArgb()).ToArray();
        Assert.Equal(expected, Pixels(display));
        var saved = Utilities.ToBytes(display, new PngBitmapEncoder());
        Assert.Equal(expected, Pixels(Utilities.ToBitmapImage(saved)));

        using var retry = Utilities.ToBitmapForRetry(display, new BmpBitmapEncoder());
        Assert.Equal(144, retry.HorizontalResolution, 2);
        Assert.Equal(120, retry.VerticalResolution, 2);
        Assert.Equal(expected, Pixels(Utilities.ToDisplayBitmapSource(retry, ImageFormat.Png)));
    }

    [Fact]
    public void NegativeStrideKeepsTopRowFirstAndDoesNotBorrowThePixelBuffer()
    {
        int[] rows = [Color.Blue.ToArgb(), Color.White.ToArgb(), Color.Red.ToArgb(), Color.Green.ToArgb()];
        var handle = GCHandle.Alloc(rows, GCHandleType.Pinned);
        BitmapSource display;
        try
        {
            using var bitmap = new Bitmap(2, 2, -8, PixelFormat.Format32bppArgb, handle.AddrOfPinnedObject() + 8);
            display = Utilities.ToDisplayBitmapSource(bitmap, ImageFormat.Bmp);
        }
        finally
        {
            handle.Free();
        }
        Array.Clear(rows);
        Assert.Equal([Color.Red.ToArgb(), Color.Green.ToArgb(), Color.Blue.ToArgb(), Color.White.ToArgb()], Pixels(display));
    }

    [Fact]
    public void IndexedInputUsesTheSourcePalette()
    {
        using var bitmap = new Bitmap(2, 1, PixelFormat.Format8bppIndexed);
        var palette = bitmap.Palette;
        palette.Entries[1] = Color.Coral;
        palette.Entries[2] = Color.Indigo;
        bitmap.Palette = palette;
        var data = bitmap.LockBits(new Rectangle(0, 0, 2, 1), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            Marshal.WriteByte(data.Scan0, 0, 2);
            Marshal.WriteByte(data.Scan0, 1, 1);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        var display = Utilities.ToDisplayBitmapSource(bitmap, ImageFormat.Bmp);
        Assert.Equal([Color.Indigo.ToArgb(), Color.Coral.ToArgb()], Pixels(display));
    }

    [Fact]
    public void JpegKeepsLegacyDecodedPixelsAndDpiWithoutRetainingTheEncodedStream()
    {
        BitmapSource display;
        BitmapImage previous;
        using (var bitmap = new Bitmap(17, 11))
        {
            bitmap.SetResolution(144, 120);
            for (var y = 0; y < bitmap.Height; y++)
                for (var x = 0; x < bitmap.Width; x++)
                    bitmap.SetPixel(x, y, (x + y) % 2 == 0 ? Color.OrangeRed : Color.Navy);
            previous = Utilities.ToBitmapImage(bitmap, ImageFormat.Jpeg);
            display = Utilities.ToDisplayBitmapSource(bitmap, ImageFormat.Jpeg);
        }

        Assert.True(display.IsFrozen);
        Assert.False(display is BitmapImage { StreamSource: not null } or BitmapFrame { Decoder: not null });
        Assert.Equal(previous.DpiX, display.DpiX, 2);
        Assert.Equal(previous.DpiY, display.DpiY, 2);
        Assert.Equal(Pixels(previous), Pixels(display));
    }

    [Fact]
    public void PinCanSwitchAndCopyBothLayersAfterSourceDisposal()
    {
        BitmapSource source;
        using (var bitmap = new Bitmap(160, 80))
        {
            using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.CornflowerBlue);
            source = Utilities.ToDisplayBitmapSource(bitmap, ImageFormat.Bmp);
        }

        // 从其他线程接收冻结源图，切换贴图和保存时都不依赖原始 Bitmap。
        WpfUiCollection.Run(() =>
        {
            List<BoxPoint> box = [new(10, 10), new(140, 10), new(140, 60), new(10, 60)];
            var overlay = ImageTranslateRenderer.CreateTranslatedOverlay(
                [new OcrLayoutBlock { Text = "ABC", BoxPoints = box, LineBoxPoints = [box] }],
                ImageTranslateOverlayTheme.Light);
            var pin = PinnedImageTranslateSnapshot.Create(source, overlay, [], [], new Rectangle(0, 0, 160, 80));
            var translated = pin.GetDisplayContent(showOriginal: false);
            var original = pin.GetDisplayContent(showOriginal: true);
            Assert.Same(source, translated.Image);
            Assert.Same(source, original.Image);
            var copy = ImageTranslateRenderer.RenderDisplayImage(translated.Image, translated.Overlay);
            Assert.False(Pixels(copy).SequenceEqual(Pixels(original.Image)));
            Assert.All(Pixels(original.Image), pixel => Assert.Equal(Color.CornflowerBlue.ToArgb(), pixel));
        });
    }

    private static int[] Pixels(BitmapSource source)
    {
        if (source.Format != PixelFormats.Bgra32)
            source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new int[source.PixelWidth * source.PixelHeight];
        source.CopyPixels(pixels, source.PixelWidth * 4, 0);
        return pixels;
    }
}
