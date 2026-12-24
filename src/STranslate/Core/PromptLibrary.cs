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
    public ImmutableDictionary<string, int> LegacyPromptMigrations { get; init; } = ImmutableDictionary<string, int>.Empty;
}

public sealed class PromptLibrary
{
    private const int LegacyMigrationVersion = 1;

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

    internal IReadOnlyList<SharedPrompt> GetTemplates() => _state.Templates;

    internal IReadOnlyList<SharedPrompt> GetTemplates(PromptKind kind) =>
        _state.Templates.Where(p => p.Kind == kind).ToArray();

    internal string? GetExplicitSelection(string serviceId) => _state.Selections.GetValueOrDefault(serviceId);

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

    internal bool HasMigratedLegacyPrompts(string serviceId) =>
        _state.LegacyPromptMigrations.GetValueOrDefault(serviceId) >= LegacyMigrationVersion;

    internal bool MigrateLegacyPrompts(string serviceId, string serviceName, PromptKind kind, IReadOnlyList<Prompt> prompts)
    {
        return Update(state =>
        {
            if (state.LegacyPromptMigrations.GetValueOrDefault(serviceId) >= LegacyMigrationVersion) return state;

            var templates = state.Templates.ToBuilder();
            var names = state.Templates.Where(p => p.Kind == kind).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? enabledId = null;
            foreach (var prompt in prompts)
            {
                if (prompt?.Items is null || prompt.Items.Any(m => m?.Role is not ("system" or "user" or "assistant") || m.Content is null))
                    throw new InvalidDataException("旧提示词包含无法迁入的消息或角色。");

                var baseName = $"{prompt.Name?.Trim()}({serviceName})";
                var name = baseName;
                for (var suffix = 1; !names.Add(name); suffix++)
                    name = $"{baseName}_{suffix}";
                var id = Guid.NewGuid().ToString("N");
                templates.Add(new(id, name, kind, [.. prompt.Items.Select(m => new PromptMessage(m.Role, m.Content))]));
                if (prompt.IsEnabled) enabledId ??= id;
            }

            var selections = state.Selections;
            var currentId = selections.GetValueOrDefault(serviceId);
            if (enabledId != null && !state.Templates.Any(p => p.Kind == kind && p.Id == currentId))
                selections = selections.SetItem(serviceId, enabledId);
            return state with
            {
                Templates = templates.ToImmutable(),
                Selections = selections,
                LegacyPromptMigrations = state.LegacyPromptMigrations.SetItem(serviceId, LegacyMigrationVersion)
            };
        }, kind, serviceId);
    }

    private static string DefaultId(PromptLibraryState state, PromptKind kind) =>
        state.Defaults.GetValueOrDefault(kind, PromptDefaults.DefaultId(kind));

    internal sealed record DefaultReplacement(SharedPrompt Prompt, bool RestoreBuiltIn);

    internal IEnumerable<DefaultReplacement> GetReplacementDefaults(IReadOnlySet<string> ids) =>
        GetReplacementDefaults(_state, ids);

    private static IEnumerable<DefaultReplacement> GetReplacementDefaults(PromptLibraryState state, IReadOnlySet<string> ids)
    {
        foreach (var kind in Enum.GetValues<PromptKind>())
        {
            if (!ids.Contains(DefaultId(state, kind))) continue;
            var remaining = state.Templates.FirstOrDefault(p => p.Kind == kind && !ids.Contains(p.Id));
            var replacement = remaining ?? PromptDefaults.Templates.FirstOrDefault(p => p.Kind == kind && !ids.Contains(p.Id))
                ?? PromptDefaults.Templates.First(p => p.Id == PromptDefaults.DefaultId(kind));
            yield return new(replacement, remaining == null);
        }
    }

    internal void Delete(SharedPrompt prompt) => Delete([prompt]);

    internal void Delete(IReadOnlyList<SharedPrompt> selected)
    {
        if (selected.Count == 0) return;
        var ids = selected.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var kind = selected[0].Kind;
        Update(state =>
        {
            var templates = state.Templates.RemoveAll(p => ids.Contains(p.Id));
            if (templates.Count == state.Templates.Count) return state;
            var defaults = state.Defaults;
            foreach (var (replacement, restoreBuiltIn) in GetReplacementDefaults(state, ids))
            {
                defaults = defaults.SetItem(replacement.Kind, replacement.Id);
                if (restoreBuiltIn) templates = templates.Add(replacement);
            }
            return state with
            {
                Templates = templates,
                Defaults = defaults,
                Selections = state.Selections.RemoveRange(state.Selections.Where(pair => ids.Contains(pair.Value)).Select(pair => pair.Key))
            };
        }, selected.All(p => p.Kind == kind) ? kind : null, null);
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

    internal void CopyServiceSelection(string sourceId, string targetId)
    {
        Update(state =>
        {
            var selection = state.Selections.GetValueOrDefault(sourceId);
            if (selection == null && !state.LegacyPromptMigrations.ContainsKey(sourceId)) return state;
            return state with
            {
                Selections = selection == null ? state.Selections : state.Selections.SetItem(targetId, selection),
                LegacyPromptMigrations = state.LegacyPromptMigrations.TryGetValue(sourceId, out var version)
                    ? state.LegacyPromptMigrations.SetItem(targetId, version) : state.LegacyPromptMigrations
            };
        }, null, targetId);
    }

    internal void ForgetService(string serviceId) =>
        Update(state => state.Selections.ContainsKey(serviceId) || state.LegacyPromptMigrations.ContainsKey(serviceId)
            ? state with
            {
                Selections = state.Selections.Remove(serviceId),
                LegacyPromptMigrations = state.LegacyPromptMigrations.Remove(serviceId)
            } : state, null, serviceId);

    internal string CopyName(SharedPrompt prompt, string suffix)
    {
        var names = GetTemplates(prompt.Kind).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = prompt.Name + suffix;
        for (var index = 2; names.Contains(name); index++)
            name = $"{prompt.Name}{suffix} {index}";
        return name;
    }

    // 交换文件只包含模板。服务选择和本地模板 ID 由各自的主程序管理。
    internal sealed class TransferTemplate
    {
        public required string Name { get; init; }
        public required PromptKind Kind { get; init; }
        public required ImmutableArray<PromptMessage> Messages { get; init; }
    }

    private sealed record TransferFile(int Version, IReadOnlyList<TransferTemplate> Templates);
    private static readonly JsonSerializerOptions TransferOptions = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter<PromptKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal IReadOnlyList<TransferTemplate> GetExportTemplates() => _state.Templates
        .Select(p => new TransferTemplate { Name = p.Name, Kind = p.Kind, Messages = p.Messages }).ToArray();

    internal async Task ExportAsync(string path, IReadOnlyList<TransferTemplate>? templates = null)
    {
        templates ??= GetExportTemplates();
        if (templates.Count == 0) return;

        path = Path.GetFullPath(path);
        if (string.Equals(path, _path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择与本地提示词配置不同的导出文件。");
        var data = new TransferFile(1, templates);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, data, TransferOptions);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static async Task<IReadOnlyList<TransferTemplate>> ReadImportAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var data = await JsonSerializer.DeserializeAsync<TransferFile>(stream, TransferOptions);
        if (data is not { Version: 1, Templates: not null } || data.Templates.Any(p =>
            p == null || string.IsNullOrWhiteSpace(p.Name) || p.Messages.IsDefaultOrEmpty ||
            p.Messages.Any(m => m == null || m.Role is not ("system" or "user" or "assistant") || string.IsNullOrWhiteSpace(m.Content))))
            throw new InvalidDataException("文件格式、版本或提示词内容无效。");

        return data.Templates;
    }

    internal async Task<int> ImportAsync(string path) => ImportTemplates(await ReadImportAsync(path));

    internal int ImportTemplates(IReadOnlyList<TransferTemplate> selected)
    {
        var added = 0;
        Update(state =>
        {
            var templates = state.Templates.ToBuilder();
            foreach (var item in selected)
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
                templates.Add(new(Guid.NewGuid().ToString("N"), name, item.Kind, item.Messages));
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
