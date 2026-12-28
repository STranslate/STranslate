using STranslate.ViewModels.Pages;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace STranslate.Views.Pages;

public partial class HistoryPage
{
    public HistoryPage(HistoryViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = ViewModel;

        InitializeComponent();
        Loaded += (_, _) => ViewModel.DialogOwner = Window.GetWindow(this);
        Unloaded += (_, _) => ViewModel.DialogOwner = null;
    }

    public HistoryViewModel ViewModel { get; }

    private void OnHistoryListPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        // ListBox 的 Ctrl+A 路由到它自己的 SelectAll 命令，搜索框和未筛选列表沿用 WPF 的行为。
        if (e.Command is not RoutedCommand { Name: nameof(ListBox.SelectAll) } ||
            string.IsNullOrWhiteSpace(ViewModel.SearchText)) return;
        e.Handled = true;
        ViewModel.SelectAllMatchesCommand.Execute(null);
    }
}
