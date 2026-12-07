using STranslate.Plugin;
using System.Collections.Immutable;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace STranslate.Core;

internal sealed record PromptLibraryState
{
    public ImmutableList<SharedPrompt> Templates { get; init; } = [.. PromptDefaults.Templates];
    public ImmutableDictionary<string, string> Selections { get; init; } = ImmutableDictionary<string, string>.Empty;
    public ImmutableDictionary<PromptKind, string> Defaults { get; init; } = ImmutableDictionary<PromptKind, string>.Empty;
}

public sealed class PromptLibrary
{
    private sealed class Storage(string path) : StorageBase<PromptLibraryState>(path)
    {
        internal void Write(PromptLibraryState state)
        {
            Data = state;
            Save();
        }
    }

    private readonly Storage _storage;
    private readonly string _path;
    private readonly object _gate = new();
    private volatile PromptLibraryState _state;

    public PromptLibrary() : this(Path.Combine(DataLocation.SettingsDirectory, "PromptLibrary.json")) { }

    internal PromptLibrary(string path)
    {
        _path = Path.GetFullPath(path);
        _storage = new(_path);
        _state = _storage.Load();
    }

    internal event Action<PromptKind?, string?>? Changed;
    internal event Action<string>? ServiceSelectionChanged;

    internal IReadOnlyList<SharedPrompt> GetTemplates(PromptKind kind) =>
        _state.Templates.Where(p => p.Kind == kind).ToArray();

    internal SharedPrompt GetSelected(string serviceId, PromptKind kind)
    {
        var state = _state;
        var id = state.Selections.GetValueOrDefault(serviceId);
        return state.Templates.FirstOrDefault(p => p.Kind == kind && p.Id == id)
            ?? state.Templates.First(p => p.Id == DefaultId(state, kind));
    }

    internal void Select(string serviceId, PromptKind kind, string id)
    {
        if (GetSelected(serviceId, kind).Id == id) return;
        if (Update(state => state.Templates.Any(p => p.Kind == kind && p.Id == id)
            ? state with { Selections = state.Selections.SetItem(serviceId, id) } : state, null, serviceId))
            ServiceSelectionChanged?.Invoke(serviceId);
    }

    internal void SaveTemplate(SharedPrompt prompt, string? selectForService = null)
    {
        Update(state =>
        {
            var index = state.Templates.FindIndex(p => p.Id == prompt.Id);
            var templates = index < 0 ? state.Templates.Add(prompt) : state.Templates.SetItem(index, prompt);
            var selections = selectForService is null ? state.Selections : state.Selections.SetItem(selectForService, prompt.Id);
            return state with { Templates = templates, Selections = selections };
        }, prompt.Kind, selectForService);
    }

    private static string DefaultId(PromptLibraryState state, PromptKind kind) =>
        state.Defaults.GetValueOrDefault(kind, PromptDefaults.DefaultId(kind));

    internal SharedPrompt? ReplacementDefault(SharedPrompt prompt) => ReplacementDefault(_state, prompt);

    private static SharedPrompt? ReplacementDefault(PromptLibraryState state, SharedPrompt prompt)
    {
        if (prompt.Id != DefaultId(state, prompt.Kind)) return null;
        return state.Templates.FirstOrDefault(p => p.Kind == prompt.Kind && p.Id != prompt.Id)
            ?? PromptDefaults.Templates.First(p => p.Kind == prompt.Kind && p.Id != prompt.Id);
    }

    internal void Delete(SharedPrompt prompt)
    {
        Update(state =>
        {
            var templates = state.Templates.RemoveAll(p => p.Id == prompt.Id);
            if (templates.Count == state.Templates.Count) return state;
            var defaults = state.Defaults;
            if (ReplacementDefault(state, prompt) is { } replacement)
            {
                defaults = defaults.SetItem(prompt.Kind, replacement.Id);
                if (!templates.Contains(replacement)) templates = templates.Add(replacement);
            }
            return state with
            {
                Templates = templates,
                Defaults = defaults,
                Selections = state.Selections.RemoveRange(state.Selections.Where(pair => pair.Value == prompt.Id).Select(pair => pair.Key))
            };
        }, prompt.Kind, null);
    }

    internal void Move(SharedPrompt prompt, int direction)
    {
        Update(state =>
        {
            var index = state.Templates.IndexOf(prompt);
            if (index < 0) return state;
            var adjacent = index + direction;
            while (adjacent >= 0 && adjacent < state.Templates.Count)
            {
                if (state.Templates[adjacent].Kind == prompt.Kind)
                    return state with { Templates = state.Templates.RemoveAt(index).Insert(adjacent, prompt) };
                adjacent += direction;
            }
            return state;
        }, prompt.Kind, null);
    }

    internal void ForgetService(string serviceId) =>
        Update(state => state.Selections.ContainsKey(serviceId)
            ? state with { Selections = state.Selections.Remove(serviceId) } : state, null, serviceId);

    internal string CopyName(SharedPrompt prompt, string suffix)
    {
        var names = GetTemplates(prompt.Kind).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = prompt.Name + suffix;
        for (var index = 2; names.Contains(name); index++)
            name = $"{prompt.Name}{suffix} {index}";
        return name;
    }

    // 交换文件只包含模板。服务选择和本地模板 ID 由各自的主程序管理。
    private sealed record TransferTemplate(string Name, [property: JsonRequired] PromptKind Kind, PromptMessage[] Messages);
    private sealed record TransferFile(int Version, TransferTemplate[] Templates);
    private static readonly JsonSerializerOptions TransferOptions = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter<PromptKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal async Task ExportAsync(string path)
    {
        path = Path.GetFullPath(path);
        if (string.Equals(path, _path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择与本地提示词配置不同的导出文件。");
        var data = new TransferFile(1, _state.Templates.Select(p =>
            new TransferTemplate(p.Name, p.Kind, [.. p.Messages])).ToArray());
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, data, TransferOptions);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal async Task<int> ImportAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var data = await JsonSerializer.DeserializeAsync<TransferFile>(stream, TransferOptions);
        if (data is not { Version: 1, Templates: not null } || data.Templates.Any(p =>
            p == null || string.IsNullOrWhiteSpace(p.Name) || p.Messages is not { Length: > 0 } ||
            p.Messages.Any(m => m == null || m.Role is not ("system" or "user" or "assistant") || string.IsNullOrWhiteSpace(m.Content))))
            throw new InvalidDataException("文件格式、版本或提示词内容无效。");

        var added = 0;
        Update(state =>
        {
            var templates = state.Templates.ToBuilder();
            foreach (var item in data.Templates)
            {
                var baseName = item.Name.Trim();
                var name = baseName;
                var suffix = 2;
                SharedPrompt? existing;
                while ((existing = templates.FirstOrDefault(p => p.Kind == item.Kind &&
                    string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))) != null &&
                    !existing.Messages.SequenceEqual(item.Messages))
                    name = $"{baseName} ({suffix++})";
                if (existing != null) continue;
                templates.Add(new(Guid.NewGuid().ToString("N"), name, item.Kind, [.. item.Messages]));
                added++;
            }
            return added == 0 ? state : state with { Templates = templates.ToImmutable() };
        }, null, null);
        return added;
    }

    private bool Update(Func<PromptLibraryState, PromptLibraryState> edit, PromptKind? kind, string? serviceId)
    {
        lock (_gate)
        {
            var next = edit(_state);
            if (ReferenceEquals(next, _state)) return false;
            _storage.Write(next);
            _state = next;
        }
        Changed?.Invoke(kind, serviceId);
        return true;
    }
}
