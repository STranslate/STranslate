using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using STranslate.Plugin;
using STranslate.Views;
using System.Diagnostics.CodeAnalysis;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace STranslate.Core;

internal sealed class ServicePromptSelection : ObservableObject, IServicePromptSelection, ILegacyPromptMigration, IDisposable
{
    private readonly PromptLibrary _library;
    private readonly string _serviceId;
    private readonly string _serviceName;
    private readonly PromptKind _kind;
    private readonly ILogger? _logger;
    private bool _refreshing;
    private readonly ObservableCollection<PromptOption> _options;

    internal ServicePromptSelection(PromptLibrary library, string serviceId, PromptKind kind, string? serviceName = null, ILogger? logger = null)
    {
        _library = library;
        _serviceId = serviceId;
        _serviceName = string.IsNullOrWhiteSpace(serviceName) ? serviceId : serviceName.Trim();
        _kind = kind;
        _logger = logger;
        Prompts = library.GetTemplates(kind);
        _options = new(Prompts.Select(p => new PromptOption(p)));
        Options = new ReadOnlyObservableCollection<PromptOption>(_options);
        library.Changed += Refresh;
    }

    public IReadOnlyList<SharedPrompt> Prompts { get; private set; }
    public IReadOnlyList<PromptOption> Options { get; }
    internal bool HasMigratedLegacyPrompts => _library.HasMigratedLegacyPrompts(_serviceId);

    public void MigrateLegacyPrompts(IReadOnlyList<Prompt> prompts)
    {
        const string source = "插件提供";
        try
        {
            MigrateLegacyPrompts(prompts, source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger?.LogWarning(ex, "旧提示词迁移失败，服务 {ServiceName}（{ServiceId}），分类 {PromptKind}，来源 {MigrationSource}。",
                _serviceName, _serviceId, _kind, source);
            throw;
        }
    }

    internal void MigrateLegacyPrompts(IReadOnlyList<Prompt> prompts, string source)
    {
        if (_library.MigrateLegacyPrompts(_serviceId, _serviceName, _kind, prompts))
            _logger?.LogInformation("旧提示词迁移完成，服务 {ServiceName}（{ServiceId}），分类 {PromptKind}，来源 {MigrationSource}，迁入 {PromptCount} 条。",
                _serviceName, _serviceId, _kind, source, prompts.Count);
    }

    [AllowNull]
    public SharedPrompt SelectedPrompt
    {
        get => _library.GetSelected(_serviceId, _kind);
        set
        {
            if (value != null) SelectedPromptId = value.Id;
        }
    }
    public string SelectedPromptId
    {
        get => SelectedPrompt.Id;
        set
        {
            if (_refreshing || string.IsNullOrEmpty(value)) return;
            try
            {
                _library.Select(_serviceId, _kind, value);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                OnPropertyChanged(nameof(SelectedPromptId));
                OnPropertyChanged(nameof(SelectedPrompt));
                AppMessageBox.Show(ex.Message);
            }
        }
    }

    public void Edit(Window owner) =>
        new SharedPromptEditWindow(_library, SelectedPrompt, _serviceId) { Owner = owner }.ShowDialog();

    private void Refresh(PromptKind? kind, string? serviceId)
    {
        var templatesChanged = kind == _kind || (kind == null && serviceId == null);
        if (!templatesChanged && serviceId != _serviceId) return;
        _refreshing = true;
        try
        {
            if (templatesChanged)
            {
                Prompts = _library.GetTemplates(_kind);
                SyncOptions();
                OnPropertyChanged(nameof(Prompts));
            }
            OnPropertyChanged(nameof(SelectedPromptId));
            OnPropertyChanged(nameof(SelectedPrompt));
        }
        finally { _refreshing = false; }
    }

    private void SyncOptions()
    {
        var byId = _options.ToDictionary(option => option.Id);
        for (var index = 0; index < Prompts.Count; index++)
        {
            var prompt = Prompts[index];
            if (!byId.TryGetValue(prompt.Id, out var option))
            {
                _options.Insert(index, new PromptOption(prompt));
                continue;
            }
            option.Name = prompt.Name;
            if (_options[index] != option)
                _options.Move(_options.IndexOf(option), index);
        }
        while (_options.Count > Prompts.Count)
            _options.RemoveAt(_options.Count - 1);
    }

    public void Dispose() => _library.Changed -= Refresh;
}
