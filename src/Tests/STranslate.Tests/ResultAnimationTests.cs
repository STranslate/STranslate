using MemoryBaseline;
using STranslate.Controls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class ResultAnimationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VisibilityIsObservedOnlyWhileLoadedAndEnabled(bool removeFromTree)
    {
        WpfUiCollection.Run(() =>
        {
            var panel = new Border { Visibility = Visibility.Collapsed };
            ResultAnimation.SetTrigger(panel, ResultAnimationTrigger.Visibility);
            panel.Visibility = Visibility.Visible;
            panel.Measure(new Size(100, 100));
            Drain();
            Assert.False(panel.IsLoaded);
            Assert.False(panel.LayoutTransform.HasAnimatedProperties);

            var host = new Grid { Children = { panel } };
            var window = new Window { Opacity = 0, ShowInTaskbar = false, ShowActivated = false, Content = host };
            try
            {
                window.Show();
                Drain();
                Assert.True(panel.IsLoaded);
                Assert.False(panel.LayoutTransform.HasAnimatedProperties);
                var first = Reveal(panel);
                if (removeFromTree) host.Children.Remove(panel);
                else panel.ClearValue(ResultAnimation.TriggerProperty);
                Drain();
                Assert.False(first.HasAnimatedProperties);
                panel.Visibility = Visibility.Collapsed;
                Drain();
                panel.Visibility = Visibility.Visible;
                Drain();
                Assert.False(panel.LayoutTransform.HasAnimatedProperties);

                if (removeFromTree) host.Children.Add(panel);
                else ResultAnimation.SetTrigger(panel, ResultAnimationTrigger.Visibility);
                Drain();
                Assert.False(panel.LayoutTransform.HasAnimatedProperties);
                Assert.NotSame(first, Reveal(panel));
            }
            finally { window.Close(); }
        });
    }

    private static ScaleTransform Reveal(FrameworkElement panel)
    {
        panel.Visibility = Visibility.Collapsed;
        Drain();
        panel.Visibility = Visibility.Visible;
        Drain();
        var scale = Assert.IsType<ScaleTransform>(panel.LayoutTransform);
        Assert.True(scale.HasAnimatedProperties);
        return scale;
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    [Fact]
    public void ReplacingExpanderTemplateStopsTheOldClockAndRestoresTheCurrentState()
    {
        WpfUiCollection.Run(() =>
        {
            static ControlTemplate CreateTemplate()
            {
                var site = new FrameworkElementFactory(typeof(ContentPresenter), "ExpandSite");
                site.SetValue(ResultAnimation.TriggerProperty, ResultAnimationTrigger.Expansion);
                return new ControlTemplate(typeof(Expander)) { VisualTree = site };
            }

            var expander = new Expander { IsExpanded = true, Template = CreateTemplate() };
            var window = new Window { Opacity = 0, ShowActivated = false, ShowInTaskbar = false, Content = expander };
            try
            {
                window.Show();
                Drain();
                var old = (ContentPresenter)expander.Template.FindName("ExpandSite", expander);
                var scale = Assert.IsType<ScaleTransform>(old.LayoutTransform);
                Assert.Equal(1, scale.ScaleY);
                Assert.False(scale.HasAnimatedProperties);
                expander.IsExpanded = false;
                Drain();
                Assert.True(scale.HasAnimatedProperties);

                expander.Template = CreateTemplate();
                Drain();
                Assert.False(old.IsLoaded);
                Assert.False(scale.HasAnimatedProperties);
                var current = (ContentPresenter)expander.Template.FindName("ExpandSite", expander);
                var replacement = Assert.IsType<ScaleTransform>(current.LayoutTransform);
                Assert.Equal(0, replacement.ScaleY);
                Assert.False(replacement.HasAnimatedProperties);
                expander.IsExpanded = true;
                Drain();
                Assert.True(replacement.HasAnimatedProperties);
                Assert.False(scale.HasAnimatedProperties);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void RowProbeCombinesBothLoadStatesWithBothRebuildMethodsAndSizes()
    {
        Assert.Equal(8, RowCase.All.Select(c => c.Name).Distinct().Count());
        foreach (var shown in new[] { false, true })
        foreach (var replace in new[] { false, true })
        {
            var totals = RowCase.All.Where(c => c.Shown == shown && c.Replace == replace)
                .Select(c => c.Count * RowCase.Rebuilds).Order();
            Assert.Equal([42, 210], totals);
        }
    }
}
