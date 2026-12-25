using STranslate.ViewModels.Pages;
using System.Windows;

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
}
