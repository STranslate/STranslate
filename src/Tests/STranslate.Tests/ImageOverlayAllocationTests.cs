using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Windows.Media;
using Xunit.Abstractions;

namespace STranslate.Tests;

// 复制到上版同一目录，分别在 Release 下独立运行并对照 OVERLAY62 输出。
[Collection("WPF UI")]
public class ImageOverlayAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void MeasureFirstDisplayOfWrappedChineseTranslation()
    {
        WpfUiCollection.Run(() =>
        {
            const int width = 600, height = 400;
            static List<BoxPoint> Box(int top, int bottom) =>
                [new(0, top), new(width, top), new(width, bottom), new(0, bottom)];

            var block = new OcrLayoutBlock
            {
                Text = string.Concat(Enumerable.Repeat("这是一段用于换行测试的中文图片翻译文字。", 25)),
                BoxPoints = Box(0, height),
                LineBoxPoints = Enumerable.Range(0, 16).Select(i => Box(25 * i, 25 * i + 23)).ToList()
            };
            var blocks = new[] { block };
            var translated = new HashSet<OcrLayoutBlock> { block };
            ImageTranslateOverlayDocument Display()
            {
                var doc = ImageTranslateRenderer.CreateTranslationResult(blocks, translated, ImageTranslateOverlayTheme.Light);
                using var context = new DrawingVisual().RenderOpen();
                ImageTranslateRenderer.DrawTranslatedOverlay(context, doc);
                return doc;
            }

            _ = Display();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var document = Display();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            var item = Assert.Single(document.Items);
            Assert.True(item.Plan.IsMultiLine);
            Assert.Equal(block.Text, string.Concat(document.SelectableWords.Select(word => word.Text)));
            var lines = document.SelectableWords.Select(word => word.VisualLineIndex).Where(index => index >= 0).Distinct().Count();
            Assert.True(lines > 1);
            // 在计时区间之外单独复现原先的逐字定位开销，用同一份排版作对照。
            IReadOnlyList<OcrWord> EagerCharacters() => OcrWordBuilder.CreateFromFormattedText(
                item.Text, item.FormattedText, item.TextPosition, item.Plan.TextClipRect, 1, preserveClippedText: true);
            _ = EagerCharacters();
            before = GC.GetAllocatedBytesForCurrentThread();
            var characters = EagerCharacters();
            var eager = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(500, characters.Count);
            output.WriteLine($"OVERLAY62 length={block.Text.Length} lines={lines} entries={document.SelectableWords.Count} bytes={allocated} eager={eager}");
        });
    }
}
