using CommunityToolkit.Mvvm.ComponentModel;
using STranslate.Plugin;
using STranslate.Views;
using System.Diagnostics.CodeAnalysis;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace STranslate.Core;

internal sealed class ServicePromptSelection : ObservableObject, IServicePromptSelection, IDisposable
{
    private readonly PromptLibrary _library;
    private readonly string _serviceId;
    private readonly PromptKind _kind;
    private bool _refreshing;
    private readonly ObservableCollection<PromptOption> _options;

    internal ServicePromptSelection(PromptLibrary library, string serviceId, PromptKind kind)
    {
        _library = library;
        _serviceId = serviceId;
        _kind = kind;
        Prompts = library.GetTemplates(kind);
        _options = new(Prompts.Select(p => new PromptOption(p)));
        Options = new ReadOnlyObservableCollection<PromptOption>(_options);
        library.Changed += Refresh;
    }

    public IReadOnlyList<SharedPrompt> Prompts { get; private set; }
    public IReadOnlyList<PromptOption> Options { get; }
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
