namespace STranslate.Plugin.Translate.OpenAI;

public class Settings : LegacyPromptSettings
{
    public OpenAIApiMode ApiMode { get; set; } = OpenAIApiMode.ChatCompletions;
    public string ApiKey { get; set; } = string.Empty;
    public string Url { get; set; } = "https://api.openai.com/";
    public string Model { get; set; } = "gpt-4o";
    public List<string> Models { get; set; } =
    [
        "gpt-4o",
        "gpt-5",
    ];
    public int MaxTokens { get; set; } = 2048;
    public double Temperature { get; set; } = 0.7;
    public bool SendTemperature { get; set; } = false;
    public string AdditionalParametersJson { get; set; } = string.Empty;
    public int TopP { get; set; } = 1;
    public int N { get; set; } = 1;
    public bool Stream { get; set; } = true;
    public int? MaxRetries { get; set; } = 3;
    public int RetryDelayMilliseconds { get; set; } = 1000;
}

public enum OpenAIApiMode
{
    ChatCompletions,
    Responses
}
