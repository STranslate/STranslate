namespace STranslate.Plugin.ModelSelection;

internal static class ModelEndpoint
{
    // 只替换当前服务的已知操作路径。末尾 # 表示用户指定了完整端点。
    internal static Uri? Resolve(string? address, string basePath, string operation, string target)
    {
        var value = address?.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return null;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(operation, StringComparison.OrdinalIgnoreCase))
            path = path[..^operation.Length];
        else if (value!.EndsWith('#'))
            return null;
        else if (path.Length == 0 || (basePath == "/api/paas/v4" && path == "/api"))
            path = basePath;
        else if (basePath.Length == 0 ? !path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            : !path.EndsWith(basePath, StringComparison.OrdinalIgnoreCase))
            return null;

        return new UriBuilder(uri) { Path = path + target, Fragment = "" }.Uri;
    }
}
