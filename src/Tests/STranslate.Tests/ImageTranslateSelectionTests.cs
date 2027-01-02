using STranslate.Controls;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class ImageTranslateSelectionTests
{
    private const string Translation = "Cloud atlas 浮云在山间缓缓散开清晨的阳光穿过枝叶落在石阶上沿着小路向前走过河边的小桥就能看到远处的村庄";
    private static readonly string FullText = $"原文{Environment.NewLine}{Translation}";

    [Fact]
    public void UnlocatedBlocksRemainInFullTextBeforeAndAfterTranslation()
    {
        WpfUiCollection.Run(() =>
        {
            var blocks = OcrLayoutAnalyzer.AnalyzeBlocks(
                [new OcrContent { Text = "第一行" }, new OcrContent { Text = "第二行" }], LayoutAnalysisMode.Auto);
            var original = CreateZoom(OcrWordBuilder.CreateFromLayoutBlocks(blocks));
            original.SelectAllText();
            Assert.Equal($"第一行{Environment.NewLine}第二行", original.SelectedText);

            blocks[0].Text = "译文";
            var result = ImageTranslateRenderer.CreateTranslationResult(blocks,
                new HashSet<OcrLayoutBlock> { blocks[0] }, ImageTranslateOverlayTheme.Light);

            Assert.Empty(result.Items);
            Assert.All(result.SelectableWords, word => Assert.True(word.BoundingBox.IsEmpty));
            var translated = CreateZoom(result.SelectableWords);
            translated.SelectAllText();
            Assert.Equal($"译文{Environment.NewLine}第二行", translated.SelectedText);
        });
    }

    [Fact]
    public void DoubleClickSelectsOnlyTheWrappedVisualLine()
    {
        WpfUiCollection.Run(() =>
        {
            var document = CreateDocument();
            var zoom = CreateZoom(document.SelectableWords);
            var line = GetReferenceLines(document)[1];

            Assert.False(zoom.IsPointOverSelectableText(new Point(0, 0)));
            Assert.DoesNotContain(document.SelectableWords, word => word.HasCharacterBoxes);
            Assert.True(zoom.SelectVisualLineAtPoint(Center(line[1])));

            Assert.Equal(LineText(line), zoom.SelectedText);
            var expanded = Assert.Single(document.SelectableWords, word => word.HasCharacterBoxes);
            Assert.Equal(zoom.SelectedText, expanded.Text);
            Assert.Same(expanded.GetCharacters(), expanded.GetCharacters());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DragAcrossWrappedLinesOnlyExpandsTheTwoEndpoints(bool backwards)
    {
        WpfUiCollection.Run(() =>
        {
            var document = CreateDocument();
            var zoom = CreateZoom(document.SelectableWords);
            var lines = GetReferenceLines(document);
            var first = lines[0][1];
            var last = lines[2][2];

            zoom.BeginTextSelection(Center(backwards ? last : first));
            zoom.ExtendTextSelection(Center(backwards ? first : last));

            Assert.Equal(Translation[first.StartIndexInFullText..last.EndIndexInFullText], zoom.SelectedText);
            Assert.Equal([LineText(lines[0]), LineText(lines[2])],
                document.SelectableWords.Where(word => word.HasCharacterBoxes).Select(word => word.Text));
            Assert.True(zoom.IsPointOverTextSelection(Center(first)));
            Assert.False(zoom.IsPointOverTextSelection(Center(lines[0][0])));
        });
    }

    [Fact]
    public void ClippedTailRemainsInFullTextAndParagraphCopy()
    {
        WpfUiCollection.Run(() =>
        {
            var document = CreateDocument(width: 40, height: 20);
            var zoom = CreateZoom(document.SelectableWords);
            Assert.True(Assert.Single(document.Items).Plan.ShouldTrim);
            Assert.True(document.SelectableWords[^1].BoundingBox.IsEmpty);

            zoom.SelectAllText();
            Assert.Equal(FullText, zoom.SelectedText);
            Assert.DoesNotContain(document.SelectableWords, word => word.HasCharacterBoxes);

            var lastLine = GetReferenceLines(document)[^1];
            var point = Center(lastLine[0]);
            Assert.True(zoom.SelectVisualLineAtPoint(point));
            Assert.Equal(LineText(lastLine), zoom.SelectedText);

            zoom.SelectTextAtPoint(point, selectParagraph: true);
            Assert.Equal(Translation, zoom.SelectedText);
        });
    }

    [Fact]
    public void PinningAnExpandedLineKeepsSelectionsAndCharacterCachesIndependent()
    {
        WpfUiCollection.Run(() =>
        {
            var document = CreateDocument();
            var source = CreateZoom(document.SelectableWords);
            var lines = GetReferenceLines(document);
            Assert.True(source.SelectVisualLineAtPoint(Center(lines[1][1])));
            var bitmap = new WriteableBitmap(200, 200, 96, 96, PixelFormats.Bgra32, null);
            bitmap.Freeze();
            var snapshot = PinnedImageTranslateSnapshot.Create(bitmap, document, [], document.SelectableWords,
                new System.Drawing.Rectangle(0, 0, 200, 200));
            var pinned = CreateZoom(snapshot.TranslatedWords);
            Assert.DoesNotContain(snapshot.TranslatedWords, word => word.HasCharacterBoxes);

            pinned.SelectTextAtPoint(Center(lines[0][1]), selectParagraph: false);

            Assert.Equal("Cloud", pinned.SelectedText);
            Assert.Equal(LineText(lines[1]), source.SelectedText);
            Assert.Single(document.SelectableWords, word => word.HasCharacterBoxes);
            Assert.Single(snapshot.TranslatedWords, word => word.HasCharacterBoxes);
            source.ClearTextSelection();
            Assert.Equal("Cloud", pinned.SelectedText);
        });
    }

    [Theory]
    [InlineData("第一行\r\n第二行\n\n最后一行")]
    [InlineData("English words with spaces, a long-word and punctuation. 中文标点，自动换行。")]
    [InlineData("没有空格的翻译Supercalifragilisticexpialidocious和结尾")]
    public void VisualLinesMatchDrawnCharacters(string text)
    {
        WpfUiCollection.Run(() =>
        {
            var document = CreateDocument(text: text);
            var zoom = CreateZoom(document.SelectableWords);
            var lines = GetReferenceLines(document);
            Assert.NotEmpty(lines);
            foreach (var line in lines)
            {
                foreach (var edge in new[] { line[0], line[^1] })
                {
                    Assert.True(zoom.SelectVisualLineAtPoint(Center(edge)));
                    Assert.Equal(text[line[0].StartIndexInFullText..line[^1].EndIndexInFullText], zoom.SelectedText);
                }
            }
            zoom.SelectAllText();
            Assert.Equal($"原文{Environment.NewLine}{text}", zoom.SelectedText);
        });
    }

    private static ImageTranslateOverlayDocument CreateDocument(int width = 150, int height = 140, string text = Translation)
    {
        List<BoxPoint> Box(int top, int bottom) =>
            [new(10, top), new(10 + width, top), new(10 + width, bottom), new(10, bottom)];

        var original = new OcrLayoutBlock { Text = "原文", BoxPoints = Box(0, 20) };
        var translated = new OcrLayoutBlock
        {
            Text = text,
            BoxPoints = Box(30, 30 + height),
            LineBoxPoints = [Box(30, 30 + height / 2), Box(30 + height / 2, 30 + height)]
        };
        return ImageTranslateRenderer.CreateTranslationResult([original, translated],
            new HashSet<OcrLayoutBlock> { translated }, ImageTranslateOverlayTheme.Light);
    }

    // 用原逐字测量结果确定鼠标位置和预期换行，不提前访问被测行的字符缓存。
    private static OcrWord[][] GetReferenceLines(ImageTranslateOverlayDocument document)
    {
        var item = Assert.Single(document.Items);
        var characters = OcrWordBuilder.CreateFromFormattedText(item.Text, item.FormattedText,
            item.TextPosition, item.Plan.TextClipRect, 1, preserveClippedText: true);
        return OcrWordBuilder.CreateIndexedCollection(characters, preserveOrder: true)
            .Where(word => word.VisualLineIndex >= 0)
            .GroupBy(word => word.VisualLineIndex)
            .Select(line => line.ToArray()).ToArray();
    }

    private static Point Center(OcrWord word) =>
        new(word.BoundingBox.Left + word.BoundingBox.Width / 2, word.BoundingBox.Top + word.BoundingBox.Height / 2);

    private static string LineText(OcrWord[] line) =>
        Translation[line[0].StartIndexInFullText..line[^1].EndIndexInFullText];

    private static ImageZoom CreateZoom(IReadOnlyList<OcrWord> words)
    {
        var zoom = new ImageZoom
        {
            OcrWords = [.. words],
            Template = new ControlTemplate(typeof(ImageZoom))
            {
                VisualTree = new FrameworkElementFactory(typeof(Canvas), "PART_InteractionCanvas")
            }
        };
        zoom.Measure(new Size(200, 200));
        zoom.Arrange(new Rect(0, 0, 200, 200));
        return zoom;
    }
}
