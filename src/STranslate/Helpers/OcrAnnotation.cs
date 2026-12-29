using STranslate.Plugin;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace STranslate.Helpers;

/// <summary>
/// 单次识别的标注。仅快照像素坐标，第一次显示或保存时再生成整张位图。
/// </summary>
internal sealed class OcrAnnotation
{
    private readonly BitmapSource _source;
    private readonly Point[][] _polygons;

    private OcrAnnotation(BitmapSource source, Point[][] polygons)
    {
        _source = source;
        _polygons = polygons;
    }

    internal BitmapSource? RenderedImage { get; private set; }

    internal static OcrAnnotation? Create(BitmapSource source, IEnumerable<List<BoxPoint>> boxes)
    {
        var polygons = boxes
            .Where(box => box is { Count: > 0 })
            .Select(box => box.Select(point => new Point(point.X, point.Y)).ToArray())
            .ToArray();
        return polygons.Length == 0 ? null : new OcrAnnotation(source, polygons);
    }

    internal BitmapSource GetImage() => RenderedImage ??= Render();

    private BitmapSource Render()
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawImage(_source, new Rect(0, 0, _source.PixelWidth, _source.PixelHeight));
            var pen = new Pen(Brushes.Red, 2);
            pen.Freeze();
            foreach (var points in _polygons)
            {
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(points[0], false, true);
                    for (var i = 1; i < points.Length; i++)
                        context.LineTo(points[i], true, false);
                }
                geometry.Freeze();
                drawing.DrawGeometry(null, pen, geometry);
            }
        }

        // 96 DPI 下每个绘制单位对应原图一个像素。
        var image = new RenderTargetBitmap(_source.PixelWidth, _source.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }
}
