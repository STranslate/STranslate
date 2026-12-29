using CommunityToolkit.Mvvm.Input;
using iNKORE.UI.WPF.Modern;
using STranslate.Controls;
using STranslate.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class HeaderActionTests
{
    private static HeaderControl CreateHeader()
    {
        var header = new HeaderControl();
        var resources = header.Resources.MergedDictionaries;
        resources.Add(new ThemeResources());
        resources.Add(new iNKORE.UI.WPF.Modern.Controls.XamlControlsResources());
        resources.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/STranslate;component/Themes/Generic.xaml") });
        return header;
    }

    private static IconButton[] Render(HeaderControl header, params string[] actions)
    {
        header.VisibleActions = actions;
        var size = new Size(900, 50);
        header.Measure(size);
        header.Arrange(new Rect(size));
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var list = Assert.IsType<ItemsControl>(header.Template.FindName("PART_Actions", header));
        Assert.Equal(actions, list.Items.Cast<string>());
        return Buttons(list).ToArray();
    }

    private static IEnumerable<IconButton> Buttons(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is IconButton button) yield return button;
            else foreach (var nested in Buttons(child)) yield return nested;
        }
    }

    [Fact]
    public void ToggleTemplatesPropagateChangesInBothDirections()
    {
        WpfUiCollection.Run(() =>
        {
            var header = CreateHeader();
            var buttons = Render(header, MainHeaderActions.HideInput, MainHeaderActions.AutoTranslate,
                MainHeaderActions.MouseSelectionTranslation, MainHeaderActions.ClipboardMonitor);
            DependencyProperty[] states = [HeaderControl.IsHideInputProperty, HeaderControl.IsAutoTranslateProperty,
                HeaderControl.IsMouseSelectionTranslationEnabledProperty, HeaderControl.IsClipboardMonitoringProperty];
            Assert.Equal(states.Length, buttons.Length);
            for (var i = 0; i < buttons.Length; i++)
            {
                var button = buttons[i];
                Assert.Equal(IconButton.IconButtonType.Toggle, button.Type);
                var toggle = Assert.IsType<ToggleButton>(button.Template.FindName("PART_ToggleButton", button));
                header.SetCurrentValue(states[i], true);
                Assert.True(toggle.IsChecked);
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                Assert.False((bool)header.GetValue(states[i]));
            }
        });
    }

    [Fact]
    public void CommandsKeepTheirOrderAndRespondToCanExecuteChangesAfterReordering()
    {
        WpfUiCollection.Run(() =>
        {
            var header = CreateHeader();
            var enabled = false;
            var previous = new RelayCommand(() => { }, () => enabled);
            header.HistoryPreviousCommand = previous;
            header.HistoryNextCommand = new RelayCommand(() => { });
            header.OcrCommand = new RelayCommand(() => { });
            header.ImageTranslateCommand = new RelayCommand(() => { });
            header.ScreenshotTranslateCommand = new RelayCommand(() => { });
            header.ColorSchemeCommand = new RelayCommand(() => { });
            var group = Render(header, MainHeaderActions.Ocr, MainHeaderActions.ImageTranslate,
                MainHeaderActions.HistoryNavigation, MainHeaderActions.ColorScheme, MainHeaderActions.ScreenshotTranslate);
            Assert.Equal([header.OcrCommand, header.ImageTranslateCommand, previous, header.HistoryNextCommand,
                header.ColorSchemeCommand, header.ScreenshotTranslateCommand], group.Select(b => b.Command));
            Assert.Empty(Render(header));
            var reordered = Render(header, MainHeaderActions.HistoryNavigation, MainHeaderActions.Ocr);
            Assert.Equal([previous, header.HistoryNextCommand, header.OcrCommand], reordered.Select(b => b.Command));
            var back = Assert.IsType<Button>(reordered[0].Template.FindName("PART_Button", reordered[0]));
            Assert.False(back.IsEnabled);
            enabled = true;
            previous.NotifyCanExecuteChanged();
            Assert.True(back.IsEnabled);
            enabled = false;
            previous.NotifyCanExecuteChanged();
            Assert.False(back.IsEnabled);
        });
    }
}
