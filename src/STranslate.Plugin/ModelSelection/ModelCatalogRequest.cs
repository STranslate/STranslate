namespace STranslate.Plugin.ModelSelection;

/// <summary>当前服务的目录配置。Url 为 null 时使用供应商的默认地址。</summary>
public sealed class ModelCatalogRequest(string? url = null, string? apiKey = null, bool requireVision = false)
{
    /// <summary>服务根地址、版本路径或完整推理端点。</summary>
    public string? Url { get; } = url;
    /// <summary>由当前服务提供的凭据。</summary>
    public string? ApiKey { get; } = apiKey;
    /// <summary>为 OCR 筛选支持图片输入和文本输出的模型。</summary>
    public bool RequireVision { get; } = requireVision;
    /// <summary>附加到当前服务请求的 HTTP 头。</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    internal Options CreateOptions(bool bearer = true)
    {
        var headers = Headers is null ? new(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase);
        if (bearer && !string.IsNullOrWhiteSpace(ApiKey))
            headers.TryAdd("Authorization", "Bearer " + ApiKey.Trim());
        return new Options { Headers = headers.Count == 0 ? null : headers };
    }
}

/// <summary>读取一个供应商的模型目录。实现应传递取消令牌，并按请求用途筛选候选。</summary>
public delegate Task<IReadOnlyList<ModelChoice>> ModelCatalogProvider(
    IHttpService http, ModelCatalogRequest request, CancellationToken cancellationToken);
