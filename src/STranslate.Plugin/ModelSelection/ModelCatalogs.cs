namespace STranslate.Plugin.ModelSelection;

/// <summary>SDK 内置的模型目录。自定义供应商可直接将自己的 ModelCatalogProvider 传给 ModelPicker。</summary>
public static class ModelCatalogs
{
    /// <summary>OpenAI 和兼容网关的模型目录。</summary>
    public static ModelCatalogProvider OpenAI { get; } = (http, request, token) =>
        CompatibleCatalog.FetchAsync(http, request, "https://api.openai.com", "/v1", token, CompatibleCatalog.Protocol.OpenAI);
    /// <summary>月之暗面 Kimi 的模型目录。</summary>
    public static ModelCatalogProvider Kimi { get; } = (http, request, token) =>
        CompatibleCatalog.FetchAsync(http, request, "https://api.moonshot.cn", "/v1", token, CompatibleCatalog.Protocol.Kimi);
    /// <summary>DeepSeek 的模型目录。</summary>
    public static ModelCatalogProvider DeepSeek { get; } = (http, request, token) =>
        CompatibleCatalog.FetchAsync(http, request, "https://api.deepseek.com", "", token);
    /// <summary>智谱 BigModel 的模型目录。</summary>
    public static ModelCatalogProvider BigModel { get; } = (http, request, token) =>
        CompatibleCatalog.FetchAsync(http, request, "https://open.bigmodel.cn", "/api/paas/v4", token);
    /// <summary>硅基流动的模型目录。</summary>
    public static ModelCatalogProvider SiliconFlow { get; } = (http, request, token) =>
        CompatibleCatalog.FetchAsync(http, request, "https://api.siliconflow.cn", "/v1", token, CompatibleCatalog.Protocol.SiliconFlow);
    /// <summary>Anthropic Claude 的模型目录。</summary>
    public static ModelCatalogProvider Claude { get; } = ClaudeCatalog.FetchAsync;
    /// <summary>Google Gemini 的模型目录。</summary>
    public static ModelCatalogProvider Gemini { get; } = GeminiCatalog.FetchAsync;
    /// <summary>Ollama 实例上已安装的模型。</summary>
    public static ModelCatalogProvider Ollama { get; } = OllamaCatalog.FetchAsync;
    /// <summary>OpenRouter 的公共或个人模型目录。</summary>
    public static ModelCatalogProvider OpenRouter { get; } = OpenRouterCatalog.FetchAsync;
    /// <summary>阿里云百炼的 Qwen-MT 翻译模型。</summary>
    public static ModelCatalogProvider QwenMt { get; } = QwenMtCatalog.FetchAsync;

    /// <summary>根据预设名称获取内置目录提供程序。</summary>
    public static ModelCatalogProvider Get(string name) => name switch
    {
        nameof(OpenAI) => OpenAI,
        nameof(Kimi) => Kimi,
        nameof(DeepSeek) => DeepSeek,
        nameof(BigModel) => BigModel,
        nameof(SiliconFlow) => SiliconFlow,
        nameof(Claude) => Claude,
        nameof(Gemini) => Gemini,
        nameof(Ollama) => Ollama,
        nameof(OpenRouter) => OpenRouter,
        nameof(QwenMt) => QwenMt,
        _ => throw new ArgumentException($"未知模型目录供应商 {name}。", nameof(name))
    };
}
