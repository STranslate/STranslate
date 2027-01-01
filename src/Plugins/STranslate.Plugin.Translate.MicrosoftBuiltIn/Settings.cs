namespace STranslate.Plugin.Translate.MicrosoftBuiltIn;

/// <summary>
/// MicrosoftBuiltIn 插件设置。
/// </summary>
public class Settings
{
    /// <summary>
    /// 请求鉴权方案。默认使用 Default 方案。
    /// </summary>
    public RequestMode RequestMode { get; set; } = RequestMode.Default;
}

/// <summary>
/// 微软内置翻译请求方案。
/// </summary>
public enum RequestMode
{
    /// <summary>
    /// Default：X-MT-Signature 方案。
    /// </summary>
    Default = 1,

    /// <summary>
    /// EdgeToken：Edge 浏览器翻译接口，无需授权（名称仅为兼容旧配置而保留）。
    /// </summary>
    EdgeToken = 2
}
