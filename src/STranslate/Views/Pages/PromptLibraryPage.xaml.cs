using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Win32;
using STranslate.Controls;
using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Views.Pages;

public partial class PromptLibraryPage
{
    private readonly PromptLibrary _library;
    private readonly ServiceManager _services;
    private readonly Internationalization _i18n;
    private readonly ISnackbar _snackbar;
    private PromptKind Kind => KindBox.SelectedIndex == 1 ? PromptKind.Ocr : PromptKind.Text;
    private SharedPrompt? Selected => TemplateList.SelectedItem as SharedPrompt;

    public PromptLibraryPage(PromptLibrary library, ServiceManager services, Internationalization i18n, ISnackbar snackbar)
    {
        _library = library;
        _services = services;
        _i18n = i18n;
        _snackbar = snackbar;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _library.Changed += LibraryChanged;
            Refresh(Selected?.Id);
        };
        Unloaded += (_, _) => _library.Changed -= LibraryChanged;
    }

    private void LibraryChanged(PromptKind? kind, string? serviceId)
    {
        if (kind == Kind || (kind == null && serviceId == null)) Refresh(Selected?.Id);
        else if (serviceId != null) UpdateActionsAndUsage();
    }

    private void Refresh(string? id)
    {
        var query = SearchBox.Text.Trim();
        var prompts = _library.GetTemplates(Kind).Where(p => p.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        TemplateList.ItemsSource = prompts;
        TemplateList.SelectedItem = prompts.FirstOrDefault(p => p.Id == id) ?? prompts.FirstOrDefault();
        UpdateActionsAndUsage();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (TemplateList != null) Refresh(Selected?.Id);
    }

    private void KindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TemplateList != null) Refresh(null);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionsAndUsage();

    private void UpdateActionsAndUsage()
    {
        EditButton.IsEnabled = CopyButton.IsEnabled = Selected != null;
        var canReorder = string.IsNullOrWhiteSpace(SearchBox.Text);
        UpButton.IsEnabled = canReorder && TemplateList.SelectedIndex > 0;
        DownButton.IsEnabled = canReorder && TemplateList.SelectedIndex >= 0 && TemplateList.SelectedIndex + 1 < TemplateList.Items.Count;
        var users = Selected == null ? [] : _services.GetPromptUsers(Selected.Id);
        UsageText.Text = Selected == null ? "" : string.Format(_i18n.GetTranslation("SharedPromptUsedBy"),
            users.Length == 0 ? _i18n.GetTranslation("None") : string.Join(" / ", users));
    }

    private void Add(object sender, RoutedEventArgs e) =>
        OpenEditor(new(Guid.NewGuid().ToString("N"), _i18n.GetTranslation("NewPrompt"), Kind,
            [new("user", Kind == PromptKind.Text ? "$content" : "")]));

    private void Edit(object sender, RoutedEventArgs e)
    {
        if (Selected is { } prompt) OpenEditor(prompt);
    }

    private void Copy(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } prompt) return;
        var name = _library.CopyName(prompt, _i18n.GetTranslation("NewPromptSuffix"));
        OpenEditor(new(Guid.NewGuid().ToString("N"), name, Kind, prompt.Messages));
    }

    private void OpenEditor(SharedPrompt prompt)
    {
        var window = new SharedPromptEditWindow(_library, prompt) { Owner = Window.GetWindow(this) };
        if (window.ShowDialog() == true)
        {
            SearchBox.Clear();
            Refresh(window.SavedId);
        }
    }

    private async void Delete(object sender, RoutedEventArgs e)
    {
        var title = _i18n.GetTranslation("Delete");
        var picker = new PromptSelectionDialog<SharedPrompt>(_library.GetTemplates(), selectAll: false, describeSelection: DescribeDeletion)
        {
            Title = title,
            PrimaryButtonText = title,
            DefaultButton = ContentDialogButton.Close
        };
        if (await picker.ShowAsync(Window.GetWindow(this)) == ContentDialogResult.Primary)
            UpdateLibrary(() => _library.Delete(picker.SelectedTemplates));
    }

    private string DescribeDeletion(IReadOnlyList<SharedPrompt> selected)
    {
        if (selected.Count == 0) return string.Empty;
        var ids = selected.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var details = new List<string>();
        foreach (var (replacement, restoreBuiltIn) in _library.GetReplacementDefaults(ids))
        {
            var kind = _i18n.GetTranslation(replacement.Kind == PromptKind.Ocr ? "Ocr" : "Translate");
            var key = restoreBuiltIn ? "SharedPromptRestoreDefault" : "SharedPromptNewDefault";
            details.Add(string.Format(_i18n.GetTranslation(key), kind, replacement.Name));
        }
        var users = _services.GetPromptUsers(ids);
        if (users.Length > 0)
            details.Add(string.Format(_i18n.GetTranslation("SharedPromptRevert"), string.Join(" / ", users)));
        return string.Join(Environment.NewLine, details);
    }

    private void MoveUp(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int direction)
    {
        if (Selected is { } prompt) UpdateLibrary(() => _library.Move(prompt, direction));
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var title = _i18n.GetTranslation("PromptImport");
        var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json", Title = title };
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            var templates = await PromptLibrary.ReadImportAsync(dialog.FileName);
            if (!IsLoaded) return;
            if (templates.Count == 0)
            {
                _snackbar.ShowInfo(_i18n.GetTranslation("PromptImportEmpty"));
                return;
            }

            var picker = new PromptSelectionDialog<PromptLibrary.TransferTemplate>(templates) { Title = title };
            if (await picker.ShowAsync(owner) != ContentDialogResult.Primary) return;
            var added = _library.ImportTemplates(picker.SelectedTemplates);
            _snackbar.ShowSuccess(string.Format(_i18n.GetTranslation("PromptImportCount"), added));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            _snackbar.ShowError(_i18n.GetTranslation("PromptImportFailed") + Environment.NewLine + ex.Message);
        }
    }

    private async void Export(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var title = _i18n.GetTranslation("PromptExport");
        var picker = new PromptSelectionDialog<PromptLibrary.TransferTemplate>(_library.GetExportTemplates()) { Title = title };
        if (await picker.ShowAsync(owner) != ContentDialogResult.Primary) return;

        var dialog = new SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json", FileName = "STranslate-prompts.json", DefaultExt = ".json",
            Title = title
        };
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            await _library.ExportAsync(dialog.FileName, picker.SelectedTemplates);
            _snackbar.ShowSuccess(_i18n.GetTranslation("ExportSuccess"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _snackbar.ShowError(_i18n.GetTranslation("ExportFailed") + Environment.NewLine + ex.Message);
        }
    }

    private void UpdateLibrary(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _snackbar.ShowError(ex.Message); }
    }
}
