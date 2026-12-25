using CommunityToolkit.Mvvm.Input;
using STranslate.Controls;
using STranslate.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class HistoryScrollTests
{
    [Fact]
    public void FullyVisiblePageCanLoadMoreWithoutScrolling()
    {
        WpfUiCollection.Run(() =>
        {
            var list = new ListBox();
            var window = new Window
            {
                Content = list, Width = 400, Height = 300, Opacity = 0,
                ShowInTaskbar = false, ShowActivated = false
            };
            var requests = 0;
            ListBoxScrollBehavior.SetScrollAtBottomCommand(list,
                new RelayCommand(() => requests++, () => requests == 0));
            void Layout()
            {
                window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }

            try
            {
                window.Show();
                Layout();
                Assert.Equal(0, requests);
                for (var i = 0; i < 20; i++)
                    list.Items.Add(new ListBoxItem { Content = i, Height = 20 });
                Layout();
                var viewer = Utilities.GetVisualChild<ScrollViewer>(list)!;
                Assert.True(viewer.ScrollableHeight > 0);
                Assert.Equal(0, requests);
                window.Height = 650;
                Layout();
                Assert.Equal(0, viewer.ScrollableHeight);
                Assert.Equal(1, requests);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
