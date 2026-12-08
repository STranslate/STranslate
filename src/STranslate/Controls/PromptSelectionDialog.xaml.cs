using iNKORE.UI.WPF.Modern.Controls;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Controls;

internal partial class PromptSelectionDialog : ContentDialog
{
    protected PromptSelectionDialog() => InitializeComponent();

    private void ToggleAll(object sender, RoutedEventArgs e)
    {
        var allSelected = AllSelected;
        if (SelectAllBox.IsChecked == allSelected) return;
        if (allSelected == true)
            TemplateList.UnselectAll();
        else
            TemplateList.SelectAll();
    }

    private bool? AllSelected => TemplateList.SelectedItems.Count switch
    {
        0 => false,
        var count when count == TemplateList.Items.Count => true,
        _ => null
    };

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        IsPrimaryButtonEnabled = TemplateList.SelectedItems.Count > 0;
        SelectAllBox.IsChecked = AllSelected;
    }
}

internal sealed class PromptSelectionDialog<T> : PromptSelectionDialog where T : class
{
    internal PromptSelectionDialog(IReadOnlyList<T> templates, bool selectAll = true, Func<IReadOnlyList<T>, string>? describeSelection = null)
    {
        TemplateList.ItemsSource = templates;
        SelectAllBox.IsEnabled = templates.Count > 0;
        if (describeSelection != null)
        {
            TemplateList.SelectionChanged += (_, _) =>
            {
                DetailsText.Text = describeSelection(SelectedTemplates);
                DetailsPanel.Visibility = DetailsText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            };
        }
        if (selectAll) TemplateList.SelectAll();
    }

    internal IReadOnlyList<T> SelectedTemplates
    {
        get
        {
            var selected = TemplateList.SelectedItems.Cast<T>().ToHashSet(ReferenceEqualityComparer.Instance);
            return TemplateList.Items.Cast<T>().Where(selected.Contains).ToArray();
        }
    }
}
