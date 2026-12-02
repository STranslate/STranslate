using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace STranslate.Plugin.Translate.OpenAI;

internal static class OpenAIProtocol
{
    private const string ChatCompletionsPath = "/chat/completions";
    private const string ResponsesPath = "/responses";

    internal static string BuildFinalUrl(string? url, OpenAIApiMode apiMode)
    {
        var suffix = apiMode == OpenAIApiMode.Responses ? ResponsesPath : ChatCompletionsPath;
        url = url?.Trim() ?? string.Empty;
        if (!url.EndsWith('#') && GetHttpUri(url) is { } uri)
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return new UriBuilder(uri) { Path = path + suffix }.Uri.AbsoluteUri;
        }
        return UrlHelper.BuildFinalUrl(url, "/v1" + suffix);
    }

    private static Uri? GetHttpUri(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri : null;

    internal static async Task<IReadOnlyList<string>> GetModelsAsync(
        IHttpService http, string? url, OpenAIApiMode apiMode, string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 完整端点只替换已知后缀，保留网关前缀、端口和查询参数。
        var configured = GetHttpUri(url?.Trim());
        if (configured is null || GetHttpUri(BuildFinalUrl(url, apiMode)) is not { } endpoint)
            return [];

        var path = endpoint.AbsolutePath.TrimEnd('/');
        string basePath;
        if (path.EndsWith(ChatCompletionsPath, StringComparison.OrdinalIgnoreCase))
            basePath = path[..^ChatCompletionsPath.Length];
        else if (path.EndsWith(ResponsesPath, StringComparison.OrdinalIgnoreCase))
            basePath = path[..^ResponsesPath.Length];
        else
            return [];

        var modelsUri = new UriBuilder(endpoint) { Path = basePath + "/models", Fragment = "" };
        var options = CreateOptions(apiKey);
        string response;
        try
        {
            response = await http.GetAsync(modelsUri.Uri.AbsoluteUri, options, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (configured.AbsolutePath == "/" &&
            ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            // 部分服务在裸域名下提供 /models。仅在路径不受支持时尝试同源入口。
            cancellationToken.ThrowIfCancellationRequested();
            modelsUri.Path = "/models";
            response = await http.GetAsync(modelsUri.Uri.AbsoluteUri, options, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(response);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new JsonException("模型列表缺少 data 数组。");

        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) &&
                id.ValueKind == JsonValueKind.String && id.GetString()?.Trim() is { Length: > 0 } model)
                ids.Add(model);
        }
        return [.. ids];
    }

    internal static Options CreateOptions(string? apiKey) => new()
    {
        Headers = string.IsNullOrWhiteSpace(apiKey) ? null : new() { ["Authorization"] = "Bearer " + apiKey.Trim() }
    };

    internal static object CreateRequest(
        OpenAIApiMode apiMode,
        string model,
        IReadOnlyCollection<PromptItem> messages,
        double temperature,
        string? additionalParametersJson = null,
        bool sendTemperature = false,
        Func<string, string>? translate = null)
    {
        var request = CreateBaseRequest(apiMode, model, JsonSerializer.SerializeToNode(messages));
        if (sendTemperature)
            request["temperature"] = temperature;

        if (!string.IsNullOrWhiteSpace(additionalParametersJson))
        {
            foreach (var (name, value) in ParseAdditionalParameters(request, additionalParametersJson, translate))
                request.Add(name, value?.DeepClone());
        }

        return request;
    }

    private static JsonObject CreateBaseRequest(OpenAIApiMode mode, string? model = null, JsonNode? messages = null)
    {
        var request = new JsonObject
        {
            ["model"] = model,
            [mode == OpenAIApiMode.Responses ? "input" : "messages"] = messages,
            ["stream"] = true
        };
        if (mode == OpenAIApiMode.Responses)
            request.Add("store", false);
        return request;
    }

    internal static JsonObject ParseAdditionalParameters(OpenAIApiMode mode, string? json, Func<string, string> translate) =>
        string.IsNullOrWhiteSpace(json) ? new JsonObject() : ParseAdditionalParameters(CreateBaseRequest(mode), json, translate);

    private static JsonObject ParseAdditionalParameters(JsonObject request, string json, Func<string, string>? translate)
    {
        string Message(string key, params object[] args)
        {
            var resource = "STranslate_Plugin_Translate_OpenAI_AdditionalParameters_" + key;
            return string.Format(translate?.Invoke(resource) ?? key, args);
        }

        try
        {
            var root = JsonElement.Parse(json);
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException(Message("ObjectRequired"));

            // JsonElement 延迟解码 Unicode 转义，提前发现嵌套键值中无法写入请求的代理项。
            if (json.Contains(@"\u", StringComparison.Ordinal))
            {
                using var writer = new Utf8JsonWriter(System.IO.Stream.Null);
                root.WriteTo(writer);
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in root.EnumerateObject())
            {
                var name = property.Name;
                if (name.Equals("temperature", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException(Message("TemperatureField"));
                if (request.Any(field => field.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new FormatException(Message("ReservedField", name));
                if (!names.Add(name))
                    throw new FormatException(Message("DuplicateField", name));
            }
            return JsonObject.Create(root)!;
        }
        catch (JsonException ex) when (ex.LineNumber is long line && ex.BytePositionInLine is long offset)
        {
            throw new FormatException(Message("InvalidJsonAt", line + 1, GetJsonColumn(json, line, offset)), ex);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new FormatException(Message("InvalidJson"), ex);
        }
    }

    private static int GetJsonColumn(string json, long line, long byteOffset)
    {
        // JSON 解析器报告 UTF-8 字节偏移，编辑器显示从 1 开始的字符列。
        var remaining = json.AsSpan();
        for (var i = 0; i < line; i++)
            remaining = remaining[(remaining.IndexOf('\n') + 1)..];

        var column = 1;
        foreach (var rune in remaining.EnumerateRunes())
        {
            if (byteOffset <= 0) break;
            byteOffset -= rune.Utf8SequenceLength;
            column++;
        }
        return column;
    }

    internal static OpenAIStreamEvent ParseStreamLine(OpenAIApiMode apiMode, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return default;

        var payload = line.StartsWith("data:", StringComparison.Ordinal)
            ? line["data:".Length..].Trim()
            : line.Trim();

        if (payload.Length == 0 || payload.Equals("[DONE]", StringComparison.Ordinal))
            return default;

        if (!payload.StartsWith('{'))
            return default;

        JsonNode? parsedData;
        try
        {
            parsedData = JsonNode.Parse(payload);
        }
        catch
        {
            // 部分 OpenAI-compatible 服务会在 SSE 中混入非 JSON 状态行。
            return default;
        }

        if (parsedData is null)
            return default;

        var errorMessage = GetErrorMessage(parsedData);
        if (!string.IsNullOrWhiteSpace(errorMessage))
            return new OpenAIStreamEvent(null, errorMessage);

        var choices = parsedData["choices"] as JsonArray;
        var textDelta = apiMode switch
        {
            OpenAIApiMode.Responses when parsedData["type"]?.ToString() == "response.output_text.delta"
                => parsedData["delta"]?.ToString(),
            OpenAIApiMode.ChatCompletions
                => choices is { Count: > 0 }
                    ? choices[0]?["delta"]?["content"]?.ToString()
                    : null,
            _ => null
        };

        return string.IsNullOrEmpty(textDelta)
            ? default
            : new OpenAIStreamEvent(textDelta, null);
    }

    private static string? GetErrorMessage(JsonNode parsedData)
    {
        if (parsedData["type"]?.ToString() == "error")
            return parsedData["message"]?.ToString();

        if (parsedData["type"]?.ToString() == "response.failed")
            return parsedData["response"]?["error"]?["message"]?.ToString();

        return parsedData["error"]?["message"]?.ToString();
    }
}

internal readonly record struct OpenAIStreamEvent(string? TextDelta, string? ErrorMessage);
