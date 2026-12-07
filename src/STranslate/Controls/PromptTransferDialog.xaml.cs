using iNKORE.UI.WPF.Modern.Controls;
using STranslate.Core;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Controls;

internal partial class PromptTransferDialog : ContentDialog
{
    internal PromptTransferDialog(IReadOnlyList<PromptLibrary.TransferTemplate> templates)
    {
        InitializeComponent();
        TemplateList.ItemsSource = templates;
        SelectAllBox.IsEnabled = templates.Count > 0;
        TemplateList.SelectAll();
    }

    internal IReadOnlyList<PromptLibrary.TransferTemplate> SelectedTemplates
    {
        get
        {
            var selected = TemplateList.SelectedItems.Cast<PromptLibrary.TransferTemplate>().ToHashSet();
            return TemplateList.Items.Cast<PromptLibrary.TransferTemplate>().Where(selected.Contains).ToArray();
        }
    }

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
