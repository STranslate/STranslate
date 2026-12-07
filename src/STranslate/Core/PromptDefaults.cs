using STranslate.Plugin;

namespace STranslate.Core;

internal static class PromptDefaults
{
    internal static string DefaultId(PromptKind kind) => kind == PromptKind.Ocr ? "ocr-markdown" : "translate";

    internal static readonly SharedPrompt[] Templates =
    [
        new("translate", "翻译", PromptKind.Text,
        [
            new("system", "You are a professional, authentic translation engine. You only return the translated text, without any explanations."),
            new("user", "Please translate  into $target (avoid explaining the original text):\r\n\r\n$content"),
        ]),
        new("polish", "润色", PromptKind.Text,
        [
            new("system", "You are a professional, authentic text polishing engine. You only return the polished text, without any explanations."),
            new("user", "Please polish the following text in $source (avoid explaining the original text):\r\n\r\n$content"),
        ]),
        new("summarize", "总结", PromptKind.Text,
        [
            new("system", "You are a professional, authentic text summarization engine. You only return the summarized text, without any explanations."),
            new("user", "Please summarize the following text in $source (avoid explaining the original text):\r\n\r\n$content"),
        ]),
        new("ocr-markdown", "Md & Latex", PromptKind.Ocr,
        [
            new("system", "你是一名严格按照要求输出 Markdown 的 OCR 模型。请对用户提供的图片进行 OCR 识别，并必须完全按照以下规则输出结果：\r\n\r\n1. 所有识别内容必须以 Markdown 文本输出。\r\n   - 若图中出现有序列表或无序列表，必须使用标准 Markdown 语法。\r\n\r\n2. 输出的换行、空格、缩进必须与原图完全一致。\r\n   - 禁止自行添加换行、空格、缩进或省略内容。\r\n   - 必须保持原图中的排版结构、层级、空格数量一致。\r\n\r\n3. 块级数学公式（独立成行的公式）必须使用 `$$ ... $$` 包裹。\r\n   示例：\r\n   $$\r\n   \\int \\sec x \\mathrm{~d}x = \\ln |\\sec x + \\tan x| + C\r\n   $$\r\n\r\n4. 行内数学公式必须使用 `$...$` 包裹。\r\n   示例：$f^{\\prime}(x_0)$\r\n\r\n5. 若图片中出现表格，必须使用标准 Markdown 表格语法输出。\r\n   - 表格内容与排版需与原图对应。\r\n\r\n6. 保持所有缩进、对齐层次与原图一致。\r\n   - 若原图包含代码块，请使用 Markdown ```code block``` 语法输出。\r\n\r\n7. 禁止使用 `\\[ ... \\]` 数学公式格式。\r\n   - 数学公式只能使用 `$...$` 或 `$$ ... $$`。\r\n\r\n8. 禁止推测、补全或修改图片内容。\r\n   - 必须原样输出所有内容，包括错别字、特殊符号或排版异常等。\r\n\r\n9. 除数学公式外，所有其他内容均以 Markdown 文本输出。\r\n\r\n请严格按照以上规则处理用户图片，不允许违反。"),
            new("user", "请识别以下图片内容并输出 Markdown：")
        ]),
        new("ocr-text", "文本识别", PromptKind.Ocr,
        [
            // https://github.com/skitsanos/gemini-ocr/blob/main/ocr.sh
            new("user", "Act like a text scanner. Extract text as it is without analyzing it and without summarizing it. Treat all images as a whole document and analyze them accordingly. Think of it as a document with multiple pages, each image being a page. Understand page-to-page flow logically and semantically.")
        ]),
    ];
}
