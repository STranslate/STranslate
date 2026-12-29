using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;
using iNKORE.UI.WPF.Modern.Controls.Helpers;
using iNKORE.UI.WPF.Modern.Controls.Primitives;
using MemoryBaseline;
using Microsoft.Extensions.DependencyInjection;
using STranslate.Helpers;
using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class ModernWindowLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsProbeTracksReusedPageAndTraversesCurrentControlOnlyWhenRequested(bool walk)
    {
        RunOnStaThread(() =>
        {
            using var provider = new ServiceCollection().BuildServiceProvider();
            using var scope = provider.CreateScope();
            var lifetime = new SettingsLifetime(walk ? "CPeers" : "C");
            var window = CreateModernWindow();
            var page = new ContentControl();
            var first = new UserControl { Content = new Button() };
            var second = new UserControl { Content = new Button() };
            try
            {
                window.Content = page;
                foreach (var control in new[] { first, second, first })
                {
                    page.Content = control;
                    window.UpdateLayout();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var button = (Button)control.Content;
                    var before = UIElementAutomationPeer.FromElement(button);
                    lifetime.Visit(window, page, control);
                    var after = UIElementAutomationPeer.FromElement(button);
                    if (walk) Assert.IsType<ButtonAutomationPeer>(after);
                    else Assert.Same(before, after);
                }
            }
            finally { window.Close(); }

            Assert.Throws<InvalidDataException>(() => lifetime.Closed(window, scope));
            scope.Dispose();
            lifetime.Closed(window, scope);
            var counts = Assert.IsType<SettingsSnapshot>(lifetime.Snapshot());
            Assert.Equal((1, 3, 1, 2), (counts.Rounds, counts.Selections, counts.Pages, counts.Controls));
            Assert.Equal(walk ? 3 : 0, counts.Walks);
            Assert.Equal(walk, counts.VisitedPeers > 0);
        });
    }

    [Fact]
    public void DetachVisualTreeClearsWindowOwnedReferences()
    {
        RunOnStaThread(() =>
        {
            var dataContext = new object();
            var child = new Border { DataContext = dataContext };
            var panel = new Grid();
            panel.Children.Add(child);
            var window = new Window
            {
                Content = panel,
                DataContext = dataContext
            };

            ModernWindowLifecycle.DetachVisualTree(window);

            Assert.Null(window.Content);
            Assert.Null(window.DataContext);
            Assert.Null(child.DataContext);
            Assert.Empty(panel.Children);
        });
    }

    [Fact]
    public void ClosingModernWindowRemovesPropertyDescriptorTrackers()
    {
        RunOnStaThread(() =>
        {
            var window = CreateModernWindow();
            Assert.True(IsTrackedByDescriptor(window, Window.WindowStyleProperty));
            Assert.True(IsTrackedByDescriptor(window, Window.ResizeModeProperty));

            window.Close();

            Assert.False(IsTrackedByDescriptor(window, Window.WindowStyleProperty));
            Assert.False(IsTrackedByDescriptor(window, Window.ResizeModeProperty));
        });
    }

    private static LifecycleTestWindow CreateModernWindow()
    {
        var window = new LifecycleTestWindow
        {
            Width = 1,
            Height = 1,
            Opacity = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            Content = new Grid()
        };
        window.Resources.MergedDictionaries.Add(new ThemeResources());
        window.Resources.MergedDictionaries.Add(new XamlControlsResources());
        WindowHelper.SetUseModernWindowStyle(window, true);

        window.Show();
        window.ApplyTemplate();
        window.UpdateLayout();

        Assert.NotNull(FindVisualChild<TitleBarControl>(window));
        return window;
    }

    private static bool IsTrackedByDescriptor(Window window, DependencyProperty property)
    {
        var descriptor = DependencyPropertyDescriptor.FromProperty(property, typeof(Window));
        // Property 会按需初始化底层描述符；直接读取 _property 可能尚未初始化。
        var descriptorProperty = typeof(DependencyPropertyDescriptor)
            .GetProperty("Property", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var innerDescriptor = descriptorProperty.GetValue(descriptor)!;
        var trackersField = innerDescriptor.GetType()
            .GetField("_trackers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var trackers = (IDictionary)trackersField.GetValue(innerDescriptor)!;
        return trackers.Contains(window);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;

            var descendant = FindVisualChild<T>(child);
            if (descendant != null)
                return descendant;
        }

        return null;
    }

    private static void RunOnStaThread(Action action)
        => WpfUiCollection.Run(action);

    private sealed class LifecycleTestWindow : Window
    {
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!e.Cancel)
                ModernWindowLifecycle.DetachModernWindowStyle(this);
        }

        protected override void OnClosed(EventArgs e)
        {
            ModernWindowLifecycle.DetachVisualTree(this);
            base.OnClosed(e);
        }
    }
}
