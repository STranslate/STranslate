using STranslate.Plugin;

namespace STranslate.Core;

internal sealed record ImageTranslateOcrOptions(
    Service Service, IOcrPlugin Plugin, LangEnum Language, ImageQuality Quality, SharedPrompt? Prompt);

/// <summary>只保存当前图的识别数据，图片和请求字节由窗口与单次识别分别管理。</summary>
internal sealed class ImageTranslateOcrSnapshot(ImageTranslateOcrOptions options, OcrResult result)
{
    internal OcrResult Result { get; } = CopyResult(result);

    // Service 按 ID 比较相等，但相同 ID 的新实例或重新加载的插件也需要重新识别。
    internal bool Matches(ImageTranslateOcrOptions current) =>
        ReferenceEquals(options.Service, current.Service) && ReferenceEquals(options.Plugin, current.Plugin) &&
        options.Language == current.Language && options.Quality == current.Quality &&
        options.Prompt?.Id == current.Prompt?.Id && options.Prompt?.Fingerprint == current.Prompt?.Fingerprint;

    private static OcrResult CopyResult(OcrResult source)
    {
        // 插件可以在扁平结果、结构行与词框之间共享对象。复制一次，避免插件复用返回值时改写旧图。
        var copies = new Dictionary<OcrContent, OcrContent>(ReferenceEqualityComparer.Instance);
        OcrContent CopyContent(OcrContent content)
        {
            if (copies.TryGetValue(content, out var existing))
                return existing;

            var copy = content is Utilities.ProjectedOcrParagraph ? new Utilities.ProjectedOcrParagraph() : new OcrContent();
            copies.Add(content, copy);
            copy.Text = content.Text;
            copy.RecognitionConfidence = content.RecognitionConfidence;
            copy.IsVertical = content.IsVertical;
            copy.BreakAfter = content.BreakAfter;
            copy.BoxPoints = CopyPoints(content.BoxPoints);
            if (content.Words is { Count: > 0 })
                copy.Words = content.Words.Select(CopyContent).ToArray();
            return copy;
        }

        return new OcrResult
        {
            IsSuccess = source.IsSuccess,
            ErrorMessage = source.ErrorMessage,
            Duration = source.Duration,
            Language = source.Language,
            OcrContents = source.OcrContents.Select(CopyContent).ToList(),
            Regions = source.Regions.Select(region => new OcrRegion
            {
                BlockType = region.BlockType,
                RecognitionConfidence = region.RecognitionConfidence,
                BoxPoints = CopyPoints(region.BoxPoints),
                Paragraphs = region.Paragraphs.Select(paragraph => new OcrParagraph
                {
                    RecognitionConfidence = paragraph.RecognitionConfidence,
                    BoxPoints = CopyPoints(paragraph.BoxPoints),
                    Lines = paragraph.Lines.Select(CopyContent).ToList()
                }).ToList()
            }).ToList()
        };
    }

    private static List<BoxPoint> CopyPoints(List<BoxPoint>? points) =>
        points?.ConvertAll(point => new BoxPoint(point.X, point.Y)) ?? [];
}
