using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Text;

namespace STranslate.Helpers;

/// <summary>
/// 负责把历史记录转换为可读的宽表 CSV 文本。
/// </summary>
public static class HistoryCsvHelper
{
    private static readonly char[] CsvEscapeChars = [',', '"', '\r', '\n'];

    /// <summary>
    /// 统一的 CSV 输出编码（UTF-8 with BOM），用于兼容 Excel 打开中文。
    /// </summary>
    public static readonly Encoding Utf8BomEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    /// <summary>
    /// 构建历史记录 CSV 文本。
    /// </summary>
    /// <param name="items">要导出的历史记录。</param>
    /// <param name="languageDisplayNameResolver">语言代码到显示名的解析委托。</param>
    /// <returns>完整 CSV 字符串。</returns>
    public static string BuildCsv(
        IReadOnlyList<HistoryModel> items,
        Func<string?, string> languageDisplayNameResolver,
        bool includeRequestDetails = false)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(languageDisplayNameResolver);

        using var writer = new StringWriter();
        var csv = new CsvWriter(writer, languageDisplayNameResolver, includeRequestDetails);
        csv.WriteHeader(items.Count == 0 ? 0 : items.Max(item => item.Data.Count));
        foreach (var item in items) csv.WriteRow(item);
        return writer.ToString();
    }

    internal static Task<bool> ExportAsync(SqlService sql, string path, IReadOnlyList<long>? ids,
        Func<string?, string> language, bool includeRequestDetails, CancellationToken token) =>
        Task.Run(() =>
        {
            var target = Path.GetFullPath(path);
            var temporary = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
            // 仅清理由本次导出成功创建的文件。与目标同目录，关闭后可直接重命名覆盖。
            var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var committed = false;
            try
            {
                using (stream)
                using (var writer = new StreamWriter(stream, Utf8BomEncoding, 16 * 1024))
                {
                    var csv = new CsvWriter(writer, language, includeRequestDetails);
                    if (!sql.ReadHistoryExport(ids, csv.WriteHeader, csv.WriteRow, token)) return false;
                }

                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
                committed = true;
                return true;
            }
            finally
            {
                if (!committed) File.Delete(temporary);
            }
        }, token);

    private sealed class CsvWriter(TextWriter writer, Func<string?, string> language, bool includeRequestDetails)
    {
        private int _engineCount;
        private int _rowNumber;

        public void WriteHeader(int engineCount)
        {
            _engineCount = engineCount;
            writer.Write("序号,记录ID,时间,原文语言,目标语言,翻译原文");
            for (var index = 1; index <= engineCount; index++)
            {
                writer.Write($",翻译引擎{index},翻译结果{index}");
                if (includeRequestDetails)
                    writer.Write($",实际发送文本{index},实际源语言{index},实际目标语言{index}");
            }
            writer.Write("\r\n");
        }

        public void WriteRow(HistoryModel item)
        {
            writer.Write(++_rowNumber);
            writer.Write(',');
            writer.Write(item.Id);
            WriteField(item.Time.ToString("yyyy-MM-dd HH:mm:ss.fffffff"));
            WriteField(BuildLanguageDisplayForExport(item.SourceLang, item.EffectiveSourceLang, language));
            WriteField(BuildLanguageDisplayForExport(item.TargetLang, item.EffectiveTargetLang, language));
            WriteField(item.SourceText);

            foreach (var data in item.Data)
            {
                WriteField(ResolveEngineName(data));
                WriteField(BuildResultText(data));
                if (!includeRequestDetails) continue;
                WriteField(data.RequestText ?? (string.IsNullOrEmpty(data.PreprocessingFingerprint) ? item.SourceText : string.Empty));
                WriteField(language(data.EffectiveSourceLang ?? item.EffectiveSourceLang ?? item.SourceLang));
                WriteField(language(data.EffectiveTargetLang ?? item.EffectiveTargetLang ?? item.TargetLang));
            }
            for (var i = item.Data.Count; i < _engineCount; i++)
                writer.Write(includeRequestDetails ? ",,,,," : ",,");
            writer.Write("\r\n");
        }

        // 从第二列开始写入前置分隔符。遇到引号时分段输出，避免复制整个长字段。
        private void WriteField(string? value)
        {
            writer.Write(',');
            if (string.IsNullOrEmpty(value)) return;
            if (value.IndexOfAny(CsvEscapeChars) < 0)
            {
                writer.Write(value);
                return;
            }

            writer.Write('"');
            var remaining = value.AsSpan();
            int quote;
            while ((quote = remaining.IndexOf('"')) >= 0)
            {
                writer.Write(remaining[..quote]);
                writer.Write("\"\"");
                remaining = remaining[(quote + 1)..];
            }
            writer.Write(remaining);
            writer.Write('"');
        }
    }

    private static string ResolveEngineName(HistoryData data)
    {
        if (!string.IsNullOrWhiteSpace(data.ServiceDisplayName))
            return data.ServiceDisplayName;

        return "Unknown";
    }

    private static string BuildResultText(HistoryData data)
    {
        if (data.DictResult != null)
            return BuildDictionarySummary(data.DictResult);

        return BuildTranslationText(data);
    }

    /// <summary>
    /// 失败时统一留空，避免把错误文案写入导出结果，方便后续筛选有效译文。
    /// </summary>
    private static string BuildTranslationText(HistoryData data)
    {
        if (data.TransResult is not { IsSuccess: true } transResult || string.IsNullOrWhiteSpace(transResult.Text))
            return string.Empty;

        var mainText = transResult.Text;
        if (data.TransBackResult is { IsSuccess: true } backResult && !string.IsNullOrWhiteSpace(backResult.Text))
            return $"{mainText}{Environment.NewLine}回译: {backResult.Text}";

        return mainText;
    }

    private static string BuildDictionarySummary(DictionaryResult dictResult)
    {
        if (dictResult.ResultType != DictionaryResultType.Success)
            return string.Empty;

        var lines = new List<string>();

        if (!string.IsNullOrWhiteSpace(dictResult.Text))
            lines.Add($"词条: {dictResult.Text.Trim()}");

        var meanings = BuildDictionaryMeanText(dictResult);
        if (!string.IsNullOrWhiteSpace(meanings))
            lines.Add($"释义: {meanings}");

        var sentences = string.Join(
            Environment.NewLine,
            dictResult.Sentences.Where(sentence => !string.IsNullOrWhiteSpace(sentence))
        );
        if (!string.IsNullOrWhiteSpace(sentences))
            lines.Add($"例句: {sentences}");

        return lines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, lines);
    }

    private static string BuildDictionaryMeanText(DictionaryResult dictResult)
    {
        var lines = dictResult.DictMeans
            .Select(mean =>
            {
                var partOfSpeech = mean.PartOfSpeech?.Trim() ?? string.Empty;
                var means = string.Join("；", mean.Means.Where(m => !string.IsNullOrWhiteSpace(m)));

                if (string.IsNullOrWhiteSpace(partOfSpeech) && string.IsNullOrWhiteSpace(means))
                    return string.Empty;
                if (string.IsNullOrWhiteSpace(partOfSpeech))
                    return means;
                if (string.IsNullOrWhiteSpace(means))
                    return partOfSpeech;

                return $"{partOfSpeech} {means}";
            })
            .Where(line => !string.IsNullOrWhiteSpace(line));

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 导出语言显示与历史页保持一致：
    /// 原始语言为 Auto 且有效语言存在时显示“Auto(有效语言)”，否则按原始语言显示。
    /// </summary>
    private static string BuildLanguageDisplayForExport(
        string? rawLanguage,
        string? effectiveLanguage,
        Func<string?, string> languageDisplayNameResolver)
    {
        var raw = string.IsNullOrWhiteSpace(rawLanguage) ? null : rawLanguage;
        if (!string.Equals(raw, nameof(LangEnum.Auto), StringComparison.OrdinalIgnoreCase))
            return languageDisplayNameResolver(raw);

        var autoText = languageDisplayNameResolver(nameof(LangEnum.Auto));
        if (!Enum.TryParse<LangEnum>(effectiveLanguage, ignoreCase: true, out var effectiveEnum) ||
            effectiveEnum == LangEnum.Auto)
            return autoText;

        return $"{autoText}({languageDisplayNameResolver(effectiveEnum.ToString())})";
    }
}
