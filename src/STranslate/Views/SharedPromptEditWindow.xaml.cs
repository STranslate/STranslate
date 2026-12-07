using CommunityToolkit.Mvvm.DependencyInjection;
using iNKORE.UI.WPF.Modern;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using iNKORE.UI.WPF.Modern.Controls;

namespace STranslate.Views;

public partial class SharedPromptEditWindow
{
    private readonly PromptLibrary _library;
    private readonly SharedPrompt _original;
    private readonly string? _serviceId;
    private readonly Internationalization _i18n = Ioc.Default.GetRequiredService<Internationalization>();
    private readonly ObservableCollection<PromptItem> _messages = [];
    internal string? SavedId { get; private set; }

    internal SharedPromptEditWindow(PromptLibrary library, SharedPrompt original, string? serviceId = null)
    {
        InitializeComponent();
        _library = library;
        _original = original;
        _serviceId = serviceId;
        RoleBox.ItemsSource = new[] { "system", "user", "assistant" };
        MessageList.ItemsSource = _messages;
        SetDraft(original);
        var users = Ioc.Default.GetRequiredService<ServiceManager>().GetPromptUsers(original.Id);
        UsageText.Text = string.Format(_i18n.GetTranslation("SharedPromptUsedBy"),
            users.Length == 0 ? _i18n.GetTranslation("None") : string.Join(" / ", users));
        VariablesText.Text = _i18n.GetTranslation(original.Kind == PromptKind.Text ? "SharedPromptTextVariables" : "SharedPromptOcrVariables");
        SaveAsButton.Visibility = serviceId is null ? Visibility.Collapsed : Visibility.Visible;
        RestoreButton.Visibility = PromptDefaults.Templates.Any(p => p.Id == original.Id) ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (Owner != null) ThemeManager.SetRequestedTheme(this, ThemeManager.GetActualTheme(Owner));
    }

    private void SetDraft(SharedPrompt prompt)
    {
        NameBox.Text = prompt.Name;
        _messages.Clear();
        foreach (var message in prompt.Messages) _messages.Add(new(message.Role, message.Content));
        MessageList.SelectedIndex = 0;
    }

    private void Restore(object sender, RoutedEventArgs e) =>
        SetDraft(PromptDefaults.Templates.First(p => p.Id == _original.Id));

    private void AddMessage(object sender, RoutedEventArgs e)
    {
        var message = new PromptItem("user");
        _messages.Add(message);
        MessageList.SelectedItem = message;
    }

    private void RemoveMessage(object sender, RoutedEventArgs e)
    {
        var index = MessageList.SelectedIndex;
        if (index < 0) return;
        _messages.RemoveAt(index);
        MessageList.SelectedIndex = Math.Min(index, _messages.Count - 1);
    }

    private void MoveMessageUp(object sender, RoutedEventArgs e) => MoveMessage(-1);
    private void MoveMessageDown(object sender, RoutedEventArgs e) => MoveMessage(1);
    private void MessageSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMessageActions();

    private void UpdateMessageActions()
    {
        var index = MessageList.SelectedIndex;
        MessageUpButton.IsEnabled = index > 0;
        MessageDownButton.IsEnabled = index >= 0 && index < _messages.Count - 1;
    }

    private void MoveMessage(int direction)
    {
        var index = MessageList.SelectedIndex;
        var target = index + direction;
        if (index >= 0 && target >= 0 && target < _messages.Count)
        {
            _messages.Move(index, target);
            UpdateMessageActions();
        }
    }

    private void Save(object sender, RoutedEventArgs e) => Commit(NameBox.Text.Trim(), false);

    private async void SaveAs(object sender, RoutedEventArgs e)
    {
        if (!ValidateMessages()) return;
        var name = new TextBox { Text = NameBox.Text.Trim(), MinWidth = 250 };
        if (string.IsNullOrEmpty(name.Text) || NameExists(name.Text))
            name.Text = _library.CopyName(_original, _i18n.GetTranslation("NewPromptSuffix"));
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel();
        content.Children.Add(name);
        content.Children.Add(error);
        var dialog = new ContentDialog
        {
            Title = _i18n.GetTranslation("SharedPromptName"),
            Content = content,
            PrimaryButtonText = _i18n.GetTranslation("SaveAs"),
            CloseButtonText = _i18n.GetTranslation("Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        name.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        name.TextChanged += (_, _) =>
        {
            var duplicate = NameExists(name.Text.Trim());
            error.Text = duplicate ? _i18n.GetTranslation("SharedPromptDuplicateName") : "";
            dialog.IsPrimaryButtonEnabled = !duplicate && !string.IsNullOrWhiteSpace(name.Text);
        };
        if (await dialog.ShowAsync(this) == ContentDialogResult.Primary)
            Commit(name.Text.Trim(), true);
    }

    private bool NameExists(string name) => _library.GetTemplates(_original.Kind)
        .Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private bool ValidateMessages()
    {
        if (_messages.Count > 0 && _messages.All(m => !string.IsNullOrWhiteSpace(m.Content))) return true;
        ErrorText.Text = _i18n.GetTranslation("SharedPromptInvalid");
        return false;
    }

    private void Commit(string name, bool saveAs)
    {
        if (!ValidateMessages()) return;
        if (name.Length == 0)
        {
            ErrorText.Text = _i18n.GetTranslation("SharedPromptInvalid");
            return;
        }
        var id = saveAs ? Guid.NewGuid().ToString("N") : _original.Id;
        if (_library.GetTemplates(_original.Kind).Any(p => p.Id != id && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            ErrorText.Text = _i18n.GetTranslation("SharedPromptDuplicateName");
            return;
        }
        try
        {
            _library.SaveTemplate(new(id, name, _original.Kind,
                [.. _messages.Select(m => new PromptMessage(m.Role, m.Content))]), saveAs ? _serviceId : null);
            SavedId = id;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText.Text = ex.Message;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) ModernWindowLifecycle.DetachModernWindowStyle(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        ModernWindowLifecycle.Release(this, null);
        base.OnClosed(e);
    }
}
