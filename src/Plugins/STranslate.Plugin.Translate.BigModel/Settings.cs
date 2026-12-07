namespace STranslate.Plugin.Translate.BigModel;

public class Settings : LegacyPromptSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Url { get; set; } = "https://open.bigmodel.cn/";
    public string Model { get; set; } = "glm-4-flash-250414";
    public List<string> Models { get; set; } =
    [
        "glm-4-flash-250414",
        "glm-4.6",
        "glm-4",
    ];
    public int MaxTokens { get; set; } = 2048;
    public double Temperature { get; set; } = 0.7;
    public int TopP { get; set; } = 1;
    public int N { get; set; } = 1;
    public bool Stream { get; set; } = true;
    public bool Thinking { get; set; } = false;
    public int? MaxRetries { get; set; } = 3;
    public int RetryDelayMilliseconds { get; set; } = 1000;
}
