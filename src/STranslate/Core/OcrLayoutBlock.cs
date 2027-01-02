using STranslate.Plugin;

namespace STranslate.Core;

internal enum OcrLayoutSource
{
    Provider,
    Smart,
    NoMerge
}

internal sealed class OcrLayoutBlock
{
    public string Text { get; set; } = string.Empty;

    public List<BoxPoint> BoxPoints { get; set; } = [];

    public List<List<BoxPoint>> LineBoxPoints { get; set; } = [];

    // 保留分析器已确定的原始文本归属，选择段落时无需按坐标重新推断。
    internal IReadOnlyList<OcrContent> SourceContents { get; init; } = [];

    // 与 SourceContents 一一对应，多个词可共用同一视觉行。为空时每条来源自成一行。
    internal IReadOnlyList<int> SourceLineIndices { get; init; } = [];

    public OcrLayoutSource Source { get; set; }

    public double Confidence { get; set; } = 1;

    // 译文只替换显示文本，复用只读的原图坐标与来源行。
    internal OcrLayoutBlock WithText(string text)
    {
        var copy = (OcrLayoutBlock)MemberwiseClone();
        copy.Text = text;
        return copy;
    }

    internal OcrContent ToOcrContent()
    {
        var source = SourceContents.Count == 1 && SourceContents[0].Text == Text ? SourceContents[0] : null;
        return new OcrContent
        {
            Text = Text,
            RecognitionConfidence = source?.RecognitionConfidence,
            IsVertical = source?.IsVertical,
            BreakAfter = source?.BreakAfter ?? OcrBreakType.None,
            Words = source?.Words ?? [],
            BoxPoints = BoxPoints.Select(point => new BoxPoint(point.X, point.Y)).ToList()
        };
    }
}
