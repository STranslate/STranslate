using System.Text.Json;
using System.Text.Json.Nodes;

namespace STranslate.Plugin.ModelSelection;

internal static class ModelJson
{
    internal static JsonArray Array(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonArray array ? array : throw new JsonException($"模型目录缺少 {key} 数组。");

    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim() : null;

    internal static bool? Supports(JsonNode? values, string modality) => values is JsonArray array
        ? array.Any(value => string.Equals(Text(value), modality, StringComparison.OrdinalIgnoreCase))
        : null;

    internal static bool? Boolean(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    internal static ModelChoice? ChatModel(JsonObject model, bool vision, bool? imageInput = null, bool? textOutput = null)
    {
        if (Text(model["id"]) is not { } id) return null;
        var metadata = model["architecture"] as JsonObject ?? model;
        var input = Supports(metadata["input_modalities"], vision ? "image" : "text") ?? (vision ? imageInput : null);
        var output = Supports(metadata["output_modalities"], "text") ?? textOutput;
        if (input == false || output == false) return null;
        return new ModelChoice(id, vision && (input is null || output is null));
    }
}
