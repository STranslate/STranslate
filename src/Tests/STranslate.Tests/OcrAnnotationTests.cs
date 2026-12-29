using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class OcrAnnotationTests
{
    [Fact]
    public void RenderOnceFromOriginalCoordinatesAndSaveAtSourcePixelSize()
    {
        WpfUiCollection.Run(() =>
        {
            var source = BitmapSource.Create(80, 60, 144, 120, PixelFormats.Bgra32, null, new byte[80 * 60 * 4], 80 * 4);
            source.Freeze();
            Assert.Null(OcrAnnotation.Create(source, [[]]));

            List<BoxPoint> box = [new(5, 10), new(65, 10), new(65, 40), new(5, 40)];
            var annotation = Assert.IsType<OcrAnnotation>(OcrAnnotation.Create(source, [box]));
            // 翻译完成后，布局块及识别结果可以被替换，不应改变识别时的标注。
            box.Clear();
            Assert.Null(annotation.RenderedImage);
            var image = annotation.GetImage();
            Assert.True(image.IsFrozen);
            Assert.Same(image, annotation.GetImage());
            var saved = Utilities.ToBitmapImage(Utilities.ToBytes(image, new PngBitmapEncoder()));
            Assert.Equal(source.PixelWidth, saved.PixelWidth);
            Assert.Equal(source.PixelHeight, saved.PixelHeight);
            Assert.Equal([0, 0, 255, 255], Pixel(saved, 25, 10));
            Assert.Equal([0, 0, 0, 0], Pixel(saved, 25, 20));
            Assert.Equal([0, 0, 0, 0], Pixel(source, 25, 10));
        });
    }

    private static byte[] Pixel(BitmapSource source, int x, int y)
    {
        var pixel = new byte[4];
        source.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel;
    }
}
