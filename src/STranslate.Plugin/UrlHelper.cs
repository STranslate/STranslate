namespace STranslate.Plugin;

/// <summary>
/// URL 路径匹配规则类型
/// </summary>
public enum UrlPathMatchRule
{
    /// <summary>
    /// OpenAI / Claude 规则，识别根地址及网关下的 /v1
    /// </summary>
    OpenAI,

    /// <summary>
    /// ChatGLM 规则，识别根地址、/api 及网关下的 /api/paas/v4
    /// </summary>
    ChatGLM,

    /// <summary>
    /// OpenRouter 规则，识别根地址及网关下的 /api/v1
    /// </summary>
    OpenRouter,

    /// <summary>
    /// 严格规则，使用根地址或完整路径。Ollama 的 /api/chat 也接受 /api 基址。
    /// </summary>
    Strict,
}

/// <summary>
/// URL 处理辅助类
/// </summary>
public static class UrlHelper
{
    /// <summary>
    /// 构建最终请求的完整 URL
    /// </summary>
    /// <param name="url">原始URL</param>
    /// <param name="path">默认路径,默认为 "/v1/chat/completions"</param>
    /// <param name="rule">路径匹配规则,默认为 OpenAI 规则</param>
    /// <returns>处理后的完整URL</returns>
    /// <remarks>
    /// 规则:
    /// <list type="bullet">
    /// <item>如果 URL 以 "#" 结尾,移除 "#" 并强制使用该地址,不添加默认路径</item>
    /// <item>如果 URL 路径匹配规则,自动添加 defaultPath</item>
    /// <item>其他情况保持原样</item>
    /// </list>
    /// </remarks>
    /// <example>
    /// <code>
    /// // 使用默认规则
    /// var url1 = UrlHelper.BuildFinalUrl("https://api.openai.com/");
    /// // 结果: https://api.openai.com/v1/chat/completions
    /// 
    /// // ChatGLM 使用自定义规则
    /// var url2 = UrlHelper.BuildFinalUrl(
    ///     "https://open.bigmodel.cn/",
    ///     "/api/paas/v4/chat/completions",
    ///     UrlPathMatchRule.ChatGLM
    /// );
    /// // 结果: https://open.bigmodel.cn/api/paas/v4/chat/completions
    /// 
    /// // 强制使用指定地址
    /// var url3 = UrlHelper.BuildFinalUrl("https://api.custom.com/my/path#");
    /// // 结果: https://api.custom.com/my/path
    /// </code>
    /// </example>
    public static string BuildFinalUrl(
        string url,
        string path = DefaultChatCompletionsPath,
        UrlPathMatchRule rule = UrlPathMatchRule.OpenAI)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        try
        {
            // 如果以 # 结尾,表示强制使用该地址
            url = url.Trim();
            if (url.EndsWith('#'))
            {
                return new UriBuilder(url[..^1]).Uri.ToString();
            }

            var builder = new UriBuilder(url);
            builder.Path = GetOperationPath(builder.Path, path, rule);
            return builder.Uri.ToString();
        }
        catch
        {
            return url;
        }
    }

    /// <summary>
    /// 在已识别的服务基址后补全操作路径，保留网关前缀。
    /// </summary>
    private static string GetOperationPath(string path, string operationPath, UrlPathMatchRule rule)
    {
        var current = path.TrimEnd('/');
        if (current.Length == 0 || (rule == UrlPathMatchRule.ChatGLM && current == "/api"))
            return operationPath;

        var basePath = rule switch
        {
            UrlPathMatchRule.OpenAI => "/v1",
            UrlPathMatchRule.ChatGLM => "/api/paas/v4",
            UrlPathMatchRule.OpenRouter => "/api/v1",
            UrlPathMatchRule.Strict when operationPath == "/api/chat" => "/api",
            _ => null
        };
        if (basePath is null) return path;
        if (current.Equals(basePath, StringComparison.OrdinalIgnoreCase)) return operationPath;
        if (current.EndsWith(basePath, StringComparison.OrdinalIgnoreCase) &&
            operationPath.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase))
            return current + operationPath[basePath.Length..];
        return path;
    }

    internal const string DefaultChatCompletionsPath = "/v1/chat/completions";
}
