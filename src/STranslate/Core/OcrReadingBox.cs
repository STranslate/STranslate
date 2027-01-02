using STranslate.Plugin;
using System.Windows;

namespace STranslate.Core;

/// <summary>按文字阅读方向排列四角。各点始终使用原图像素坐标。</summary>
internal readonly record struct OcrReadingBox(Point Start, Point End, Point BottomEnd, Point BottomStart)
{
    internal Vector Baseline => (End - Start) + (BottomEnd - BottomStart);

    internal static OcrReadingBox From(OcrContent content)
    {
        var points = content.BoxPoints;
        OcrReadingBox box;
        if (points.Count == 4)
        {
            var start = At(0);
            var end = At(1);
            var bottom = At(3);
            if (Vector.CrossProduct(end - start, bottom - start) < 0)
                (end, bottom) = (bottom, end);
            box = new(start, end, At(2), bottom);
        }
        else
        {
            var rect = BoxPointLayout.BoundingRect(points);
            box = new(rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft);
        }

        // OCR 可能从文字首端开始绕框，也可能总从图片左上角开始。后者的竖排字沿侧边向下读。
        var side = (box.BottomStart - box.Start) + (box.BottomEnd - box.End);
        if (content.IsVertical == true ? Math.Abs(side.Y) > Math.Abs(box.Baseline.Y) :
            content.IsVertical == null && side.Length > box.Baseline.Length * 1.6 && content.Text.Length >= 2 &&
            !content.Text.Contains('\n') && content.Text.Any(TextHelper.IsCjk))
            return new(box.End, box.BottomEnd, box.BottomStart, box.Start);

        return box;

        Point At(int index) => new(points[index].X, points[index].Y);
    }

    internal Rect CharacterBounds(int index, int count)
    {
        var from = (double)index / count;
        var to = (double)(index + 1) / count;
        var top = End - Start;
        var bottom = BottomEnd - BottomStart;
        var bounds = new Rect(Start + top * from, Start + top * to);
        bounds.Union(BottomStart + bottom * from);
        bounds.Union(BottomStart + bottom * to);
        return bounds;
    }
}
