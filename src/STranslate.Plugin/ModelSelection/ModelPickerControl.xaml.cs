using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace STranslate.Plugin.ModelSelection;

/// <summary>提供手动编辑、获取和取消的 WPF 模型设置控件。</summary>
public partial class ModelPickerControl
{
    /// <summary>创建模型设置控件。DataContext 为 ModelPicker。</summary>
    public ModelPickerControl() => InitializeComponent();

    private ModelPicker? Picker => ModelBox.DataContext as ModelPicker;

    private void OnSettingsUnloaded(object sender, RoutedEventArgs e) => Picker?.RefreshModelsCommand.Cancel();

    private void OnModelSelected(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ModelComboBox { IsLoaded: true, IsUpdatingItems: false, SelectedItem: ModelChoice choice, DataContext: ModelPicker picker }
            && picker.Model != choice.Id)
            picker.CommitModel(choice.Id);
    }

    private void OnModelLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ModelBox.IsKeyboardFocusWithin && !ModelBox.IsDropDownOpen && e.NewFocus != RefreshButton)
            Picker?.CommitModel(ModelBox.Text);
    }

    private void OnModelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !ModelBox.IsDropDownOpen)
            Picker?.CommitModel(ModelBox.Text);
    }
}
