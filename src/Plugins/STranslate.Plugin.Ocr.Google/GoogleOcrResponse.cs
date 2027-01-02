using System.Text;
using System.Text.Json;
using System.Windows;

namespace STranslate.Plugin.Ocr.Google;

internal static class GoogleOcrResponse
{
    internal static OcrResult Parse(JsonElement root, OcrRequest request)
    {
        var result = new OcrResult();
        if (root.ValueKind != JsonValueKind.Object)
            return result.Fail("Google OCR 响应格式无效");

        var response = root.Children("responses").FirstOrDefault();
        var error = root.Field("error");
        if (error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            error = response.Field("error");
        if (error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            // 服务端错误消息可能回显密钥或图片，只保留数字错误码。
            var code = error.Field("code");
            return result.Fail(code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number)
                ? $"Google OCR 请求失败（错误码 {number}）" : "Google OCR 请求失败");
        }

        // 普通 OCR 继续按 textAnnotations 的词序输出，跳过第 0 项整图文本。
        foreach (var annotation in response.Children("textAnnotations").Skip(1))
        {
            var text = annotation.Text("description");
            if (!string.IsNullOrWhiteSpace(text))
                result.OcrContents.Add(new OcrContent
                {
                    Text = text,
                    BoxPoints = ReadBox(annotation.Field("boundingPoly"), request)
                });
        }

        var fullText = response.Field("fullTextAnnotation");
        if (fullText.ValueKind != JsonValueKind.Object)
            return result;

        var annotations = new AnnotationIndex(result.OcrContents);
        foreach (var block in fullText.Children("pages").SelectMany(page => page.Children("blocks")))
        {
            var region = new OcrRegion
            {
                BlockType = block.Text("blockType"),
                RecognitionConfidence = Confidence(block),
                BoxPoints = ReadBox(block.Field("boundingBox"), request)
            };
            foreach (var source in block.Children("paragraphs"))
                region.Paragraphs.AddRange(ReadParagraphs(source, annotations, request));

            if (region.Paragraphs.Count > 0)
                result.Regions.Add(region);
        }

        if (result.OcrContents.Count == 0)
        {
            // 只有层级时，完整词框仍可供普通 OCR 选词。缺框段落由宿主按段落框投影。
            var lines = result.Regions.SelectMany(region => region.Paragraphs).SelectMany(p => p.Lines).ToList();
            if (lines.Count > 0 && lines.All(line => line.BoxPoints.Count > 0))
                result.OcrContents.AddRange(lines.SelectMany(line => line.Words));
            else if (lines.Count == 0 && fullText.Text("text") is { Length: > 0 } text)
                result.OcrContents.Add(new OcrContent { Text = text });
        }

        return result;
    }

    private static List<OcrParagraph> ReadParagraphs(JsonElement source, AnnotationIndex annotations, OcrRequest request)
    {
        var paragraphs = new List<OcrParagraph>();
        var paragraph = new OcrParagraph();
        var hasConflict = false;
        var discardedParagraph = false;
        var words = new List<OcrContent>();
        var lineText = new StringBuilder();
        var wordText = new StringBuilder();
        foreach (var word in source.Children("words"))
        {
            wordText.Clear();
            var before = Break(word, prefix: true);
            var after = Break(word, prefix: false);
            foreach (var symbol in word.Children("symbols"))
            {
                before ??= Break(symbol, prefix: true);
                after ??= Break(symbol, prefix: false);
                wordText.Append(symbol.Text("text"));
            }

            ApplyBreak(before);
            if (wordText.Length == 0)
            {
                hasConflict |= annotations.HasWords;
                ApplyBreak(after);
                continue;
            }
            var box = ReadBox(word.Field("boundingBox"), request);
            if (box.Count == 0)
                box = Union(word.Children("symbols").Select(symbol => ReadBox(symbol.Field("boundingBox"), request)));

            var content = annotations.Resolve(wordText.ToString(), box, after == OcrBreakType.Hyphen);
            if (content == null)
            {
                hasConflict = true;
                ApplyBreak(after);
                continue;
            }

            if (words.Count > 0 && !char.IsWhiteSpace(lineText[^1]) && HasWordGap(words[^1], content))
                lineText.Append(' ');
            content.RecognitionConfidence = Confidence(word);
            words.Add(content);
            lineText.Append(content.Text);
            ApplyBreak(after);
        }

        FinishParagraph();
        // 网关可能将多个段落放进一个 paragraphs 元素。拆开后由宿主根据各自行框计算段落框。
        if (!discardedParagraph && paragraphs.Count == 1)
        {
            paragraphs[0].BoxPoints = ReadBox(source.Field("boundingBox"), request);
            paragraphs[0].RecognitionConfidence = Confidence(source);
        }
        return paragraphs;

        void ApplyBreak(OcrBreakType? type)
        {
            if (type == null)
                return;
            if (words.Count > 0)
                words[^1].BreakAfter = type.Value;
            switch (type)
            {
                case OcrBreakType.Space or OcrBreakType.SureSpace when words.Count > 0:
                    if (!char.IsWhiteSpace(lineText[^1]))
                        lineText.Append(' ');
                    break;
                case OcrBreakType.Hyphen when words.Count > 0:
                    // Vision 的断词标记有时省略末尾的连字符。只在行文中还原，保留原词用于核对。
                    if (lineText[^1] is not ('-' or '\u00ad' or '\u2010'))
                        lineText.Append('-');
                    FinishLine();
                    break;
                case OcrBreakType.LineWrap:
                    FinishLine();
                    break;
                case OcrBreakType.LineBreak:
                    FinishParagraph();
                    break;
            }
        }

        void FinishLine()
        {
            if (words.Count == 0)
                return;
            paragraph.Lines.Add(new OcrContent
            {
                Text = lineText.ToString().TrimEnd(),
                BoxPoints = Union(words.Select(word => word.BoxPoints)),
                BreakAfter = words[^1].BreakAfter,
                Words = words
            });
            words = [];
            lineText.Clear();
        }

        void FinishParagraph()
        {
            FinishLine();
            if (!hasConflict && paragraph.Lines.Count == 0)
                return;
            // 缺框的多词行无法同扁平词逐一核对，交给宿主按原词处理，防止整行重复。
            if (hasConflict || annotations.HasWords && paragraph.Lines.Any(line => line.BoxPoints.Count == 0 && line.Words.Count > 1))
                discardedParagraph = true;
            else
                paragraphs.Add(paragraph);
            hasConflict = false;
            paragraph = new OcrParagraph();
        }
    }

    private static bool HasWordGap(OcrContent previous, OcrContent current)
    {
        // 部分兼容接口省略 SPACE，仅在非中日韩文字的词框之间有明确间隙时补空格。
        var left = previous.Text[^1];
        var right = current.Text[0];
        if (!char.IsLetterOrDigit(left) || !char.IsLetterOrDigit(right) || TextHelper.IsCjk(left) || TextHelper.IsCjk(right))
            return false;

        var first = Bounds(previous.BoxPoints);
        var second = Bounds(current.BoxPoints);
        return !first.IsEmpty && !second.IsEmpty && second.Left - first.Right >= Math.Min(first.Height, second.Height) * 0.15;
    }

    private static float? Confidence(JsonElement source) =>
        source.Field("confidence") is { ValueKind: JsonValueKind.Number } field &&
        field.TryGetSingle(out var value) && value is >= 0 and <= 1 ? value : null;

    private static OcrBreakType? Break(JsonElement source, bool prefix)
    {
        var detected = source.Field("property").Field("detectedBreak");
        var isPrefix = detected.Field("isPrefix").ValueKind == JsonValueKind.True;
        return isPrefix != prefix ? null : detected.Text("type") switch
        {
            "SPACE" or "SPACES" => OcrBreakType.Space,
            "SURE_SPACE" => OcrBreakType.SureSpace,
            "EOL_SURE_SPACE" => OcrBreakType.LineWrap,
            "HYPHEN" => OcrBreakType.Hyphen,
            "LINE_BREAK" => OcrBreakType.LineBreak,
            _ => null
        };
    }

    private sealed class AnnotationIndex(List<OcrContent> annotations)
    {
        private readonly ILookup<string, OcrContent> _byText = annotations.ToLookup(word => word.Text);
        private readonly HashSet<OcrContent> _matched = [];
        internal bool HasWords => annotations.Count > 0;

        internal OcrContent? Resolve(string text, List<BoxPoint> box, bool hyphenated)
        {
            if (!HasWords)
                return new OcrContent { Text = text, BoxPoints = box };

            // 同一词在两种表示中可能有取整差异。统一复用扁平词，避免宿主重复计入。
            var candidates = _byText[text];
            if (hyphenated && !candidates.Any())
                candidates = _byText[text.EndsWith('-') ? text[..^1] : text + "-"];
            var bounds = Bounds(box);
            foreach (var candidate in candidates)
            {
                if (_matched.Contains(candidate))
                    continue;
                var other = Bounds(candidate.BoxPoints);
                if (bounds.IsEmpty || other.IsEmpty)
                {
                    if (candidates.Count() != 1)
                        continue;
                    if (other.IsEmpty)
                        candidate.BoxPoints = box;
                    _matched.Add(candidate);
                    return candidate;
                }

                if (Math.Abs(bounds.Left - other.Left) <= 1 && Math.Abs(bounds.Top - other.Top) <= 1 &&
                    Math.Abs(bounds.Right - other.Right) <= 1 && Math.Abs(bounds.Bottom - other.Bottom) <= 1)
                {
                    _matched.Add(candidate);
                    return candidate;
                }
            }

            // 不同分词、相同位置的异文或坐标冲突只让当前段落回退。保留层级中独有的独立行。
            if (bounds.IsEmpty || candidates.Any() || annotations.Any(word => bounds.IntersectsWith(Bounds(word.BoxPoints))))
                return null;
            return new OcrContent { Text = text, BoxPoints = box };
        }
    }

    private static List<BoxPoint> ReadBox(JsonElement box, OcrRequest request)
    {
        var vertices = box.Field("vertices");
        var normalized = vertices.ValueKind != JsonValueKind.Array;
        if (normalized && request.PixelWidth > 0 && request.PixelHeight > 0)
            vertices = box.Field("normalizedVertices");
        if (vertices.ValueKind != JsonValueKind.Array || vertices.GetArrayLength() != 4)
            return [];

        var points = new List<BoxPoint>(4);
        foreach (var vertex in vertices.EnumerateArray())
        {
            if (vertex.ValueKind != JsonValueKind.Object)
                return [];
            var x = Coordinate(vertex.Field("x")) * (normalized ? request.PixelWidth : 1);
            var y = Coordinate(vertex.Field("y")) * (normalized ? request.PixelHeight : 1);
            if (!float.IsFinite(x) || !float.IsFinite(y))
                return [];
            points.Add(new BoxPoint(x, y));
        }

        return BoxPoint.IsValidQuadrilateral(points) ? points : [];

        // Google 省略坐标值为零的分量，空对象就是原点。
        static float Coordinate(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Undefined)
                return 0;
            return value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var number) ? number : float.NaN;
        }
    }

    private static List<BoxPoint> Union(IEnumerable<List<BoxPoint>> boxes)
    {
        // Vision 的顶点随文字旋转。先沿第一个词的基线投影，再把外接框还原到原图。
        var direction = new Vector();
        var bounds = Rect.Empty;
        var count = 0;
        List<BoxPoint>? first = null;
        foreach (var box in boxes)
        {
            if (box.Count != 4)
                return [];
            if (count++ == 0)
            {
                first = box;
                direction = new Vector(box[1].X - box[0].X, box[1].Y - box[0].Y);
                direction.Normalize();
            }
            foreach (var point in box)
            {
                var p = new Vector(point.X, point.Y);
                bounds.Union(new Point(direction * p, Vector.CrossProduct(direction, p)));
            }
        }
        if (count < 2)
            return first ?? [];
        return [ToImage(bounds.TopLeft), ToImage(bounds.TopRight), ToImage(bounds.BottomRight), ToImage(bounds.BottomLeft)];

        BoxPoint ToImage(Point point) => new((float)(point.X * direction.X - point.Y * direction.Y),
            (float)(point.X * direction.Y + point.Y * direction.X));
    }

    private static Rect Bounds(List<BoxPoint> points)
    {
        var bounds = Rect.Empty;
        foreach (var point in points)
            bounds.Union(new Point(point.X, point.Y));
        return bounds;
    }

    private static JsonElement Field(this JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(this JsonElement node, string name) =>
        node.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IEnumerable<JsonElement> Children(this JsonElement node, string name) =>
        node.Field(name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
