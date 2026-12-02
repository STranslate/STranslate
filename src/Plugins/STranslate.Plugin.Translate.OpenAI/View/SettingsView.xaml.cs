using STranslate.Plugin.Translate.OpenAI.ViewModel;
using System.Windows.Input;

namespace STranslate.Plugin.Translate.OpenAI.View;

public partial class SettingsView
{
    public SettingsView() => InitializeComponent();

    private void CommitModel() => (DataContext as SettingsViewModel)?.CommitModel(ModelBox.Text);

    private void OnModelDropDownClosed(object sender, EventArgs e) => CommitModel();

    private void OnModelLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ModelBox.IsKeyboardFocusWithin && !ModelBox.IsDropDownOpen)
            CommitModel();
    }

    private void OnModelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !ModelBox.IsDropDownOpen)
            CommitModel();
    }
}
