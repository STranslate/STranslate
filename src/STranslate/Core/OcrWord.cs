using System.Windows;

namespace STranslate.Core;

/// <summary>
/// 表示图片文本选择中的可索引文本片段及其图像坐标框。
/// </summary>
public class OcrWord
{
    public string Text { get; set; } = string.Empty;

    public Rect BoundingBox { get; set; }

    internal int VisualLineIndex { get; set; } = -1;

    internal int ParagraphIndex { get; set; } = -1;

    /// <summary>
    /// 该单词在全文中的起始索引
    /// </summary>
    public int StartIndexInFullText { get; set; }

    public int EndIndexInFullText => StartIndexInFullText + Text.Length;

    internal virtual bool HasCharacterBoxes => false;

    internal virtual IReadOnlyList<OcrWord> GetCharacters() => [this];

    internal virtual OcrWord CloneForSelection() => (OcrWord)MemberwiseClone();
}

/// <summary>复用绘制项的排版信息。块内偏移固定，全文索引由分组完成后统一分配。</summary>
internal sealed class OcrTranslatedLine(ImageTranslateOverlayItem item, int offset) : OcrWord
{
    private IReadOnlyList<OcrWord>? _characters;

    internal override bool HasCharacterBoxes => _characters != null;

    internal override IReadOnlyList<OcrWord> GetCharacters()
    {
        if (_characters != null)
            return _characters;

        var characters = OcrWordBuilder.CreateFromFormattedText(
            Text, item.FormattedText, item.TextPosition, item.Plan.TextClipRect,
            scaleFactor: 1, preserveClippedText: true, textOffset: offset);

        for (var i = 0; i < characters.Count; i++)
        {
            var character = characters[i];
            character.StartIndexInFullText = StartIndexInFullText + i;
            character.ParagraphIndex = ParagraphIndex;
            if (!character.BoundingBox.IsEmpty)
                character.VisualLineIndex = VisualLineIndex;
        }
        return _characters = characters;
    }

    internal override OcrWord CloneForSelection()
    {
        var copy = (OcrTranslatedLine)MemberwiseClone();
        copy._characters = null;
        return copy;
    }
}
