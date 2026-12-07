using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;

namespace STranslate.Plugin;

/// <summary>模板支持的输入类型。</summary>
public enum PromptKind
{
    /// <summary>翻译、润色或总结文本。</summary>
    Text,
    /// <summary>识别图片中的内容。</summary>
    Ocr
}

/// <summary>模板中一条有序消息。</summary>
/// <param name="Role">共享角色 system、user 或 assistant。</param>
/// <param name="Content">带占位符的消息正文。</param>
public sealed record PromptMessage(string Role, string Content);

/// <summary>插件按实际模型的协议选择系统指令的位置。</summary>
public enum SystemPromptPlacement
{
    /// <summary>在消息列表内保留 system。</summary>
    Message,
    /// <summary>将开头的系统指令提取到单独的请求字段。</summary>
    Separate,
    /// <summary>接口只接受对话消息时，将开头的指令并入首条用户消息。</summary>
    FirstUser
}

/// <summary>渲染后的供应商角色消息及可选的独立系统指令。</summary>
public sealed record RenderedPrompt(string? SystemInstruction, List<PromptItem> Messages);

/// <summary>宿主持有的不可变模板。一次操作内可以安全地在多个请求之间复用。</summary>
public sealed class SharedPrompt(string id, string name, PromptKind kind, ImmutableArray<PromptMessage> messages)
{
    /// <summary>稳定的模板标识，重命名后仍可用于引用。</summary>
    public string Id { get; } = id;
    /// <summary>用于选择器显示的模板名称。</summary>
    public string Name { get; } = name;
    /// <summary>模板的输入类型。</summary>
    public PromptKind Kind { get; } = kind;
    /// <summary>按发送顺序排列的消息。</summary>
    public ImmutableArray<PromptMessage> Messages { get; } = messages;

    /// <summary>正文和角色的内容指纹，用于缓存比较。</summary>
    [JsonIgnore]
    public string Fingerprint { get; } = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(messages)));

    /// <summary>使用服务商的语言名称和本次输入生成请求消息。</summary>
    public List<PromptItem> Render(string? source, string target, string? text)
        => Render(source, target, text, SystemPromptPlacement.Message).Messages;

    /// <summary>按供应商的系统指令位置和助手角色名称构建消息，原模板保持只读。</summary>
    public RenderedPrompt Render(string? source, string target, string? text,
        SystemPromptPlacement systemPlacement, string assistantRole = "assistant")
    {
        var messages = new List<PromptItem>();
        var instructions = new List<string>();
        foreach (var message in Messages)
        {
            var content = message.Content;
            if (source is not null) content = content.Replace("$source", source);
            content = content.Replace("$target", target);
            if (text is not null) content = content.Replace("$content", text);
            if (message.Role == "system" && systemPlacement != SystemPromptPlacement.Message)
            {
                if (messages.Count != 0)
                    throw new NotSupportedException("此接口只能在对话开头设置系统指令。");
                instructions.Add(content);
                continue;
            }
            var role = message.Role switch
            {
                "assistant" => assistantRole,
                "system" or "user" => message.Role,
                _ => throw new NotSupportedException($"不支持的共享消息角色：{message.Role}")
            };
            messages.Add(new PromptItem(role, content));
        }
        var system = instructions.Count == 0 ? null : string.Join("\n\n", instructions);
        if (systemPlacement == SystemPromptPlacement.FirstUser && system != null)
        {
            if (messages.Count > 0 && messages[0].Role == "user")
                messages[0].Content = system + "\n\n" + messages[0].Content;
            else
                messages.Insert(0, new("user", system));
            system = null;
        }
        return new(system, messages);
    }
}

/// <summary>宿主在调用插件 Init 前绑定本服务的选择器。</summary>
public interface ISharedPromptPlugin
{
    /// <summary>此插件支持的模板类型。</summary>
    PromptKind PromptKind { get; }
    /// <summary>宿主为当前服务提供的模板选择器。</summary>
    IServicePromptSelection PromptSelection { get; set; }
}

/// <summary>从旧版服务配置的 Prompts 字段迁入共享库的插件设置。</summary>
public abstract class LegacyPromptSettings
{
    /// <summary>迁移成功后清空。保留原始 JSON，以便写入失败时随服务配置保存并重试。</summary>
    [JsonPropertyName("Prompts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? LegacyPrompts { get; set; }
}

/// <summary>选择器提供的可选能力，供使用其他旧配置格式的插件在 Init 中迁移。</summary>
public interface ILegacyPromptMigration
{
    /// <summary>按本服务迁入旧模板和第一条启用项。成功后可以清理原配置。</summary>
    void MigrateLegacyPrompts(IReadOnlyList<Prompt> prompts);
}

/// <summary>选择器中按 ID 保持稳定的条目。改名时通知界面。</summary>
public sealed class PromptOption : ObservableObject
{
    internal PromptOption(SharedPrompt prompt) => (Id, _name) = (prompt.Id, prompt.Name);
    private string _name;
    /// <summary>提示词 ID。</summary>
    public string Id { get; }
    /// <summary>下拉框显示的名称。</summary>
    public string Name { get => _name; internal set => SetProperty(ref _name, value); }
}

/// <summary>单个服务的选择和编辑入口，由主程序实现。</summary>
public interface IServicePromptSelection : INotifyPropertyChanged
{
    /// <summary>供下拉框绑定的条目，保存提示词时保留已有条目。</summary>
    IReadOnlyList<PromptOption> Options { get; }
    /// <summary>此服务可使用的模板，按库中的顺序排列。</summary>
    IReadOnlyList<SharedPrompt> Prompts { get; }
    /// <summary>当前服务实例保存的模板标识。</summary>
    string SelectedPromptId { get; set; }
    /// <summary>当前选中的不可变模板。</summary>
    [AllowNull]
    SharedPrompt SelectedPrompt { get; set; }
    /// <summary>在指定窗口中打开当前共享模板的编辑器。</summary>
    void Edit(Window owner);
}
