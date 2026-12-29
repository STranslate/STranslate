using STranslate.Controls;
using STranslate.Core;
using STranslate.ViewModels;
using STranslate.Views;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 对照只改变隐藏期的布局范围。未指定策略时始终走发布包自己的实现。
    private static void MeasureWarmup(MainWindow main, string strategy)
    {
        main.ApplyTemplate();
        if (strategy == "minimal") return;

        var content = (UIElement)main.Content;
        var width = double.IsNaN(main.Width) ? main.MinWidth : Math.Max(main.MinWidth, main.Width);
        var size = new Size(width, main.MaxHeight);
        if (strategy == "full")
        {
            content.Measure(size);
            return;
        }

        // 单独测量标题栏和输入区。测量整棵树后再恢复结果区的可见性会在空闲时重新触发布局。
        Descendants(content).OfType<HeaderControl>().Single().Measure(size);
        var input = (FrameworkElement)main.FindName("PART_Input");
        foreach (UIElement child in ((Panel)input.Parent).Children)
            if (child is not OutputControl) child.Measure(size);
    }

    private static async Task VerifyWarmupAsync(MainWindow main, Settings settings, string? strategy)
    {
        var header = Descendants((DependencyObject)main.Content).OfType<HeaderControl>().Single();
        var input = (FrameworkElement)main.FindName("PART_Input");
        var output = ((Panel)input.Parent).Children.OfType<OutputControl>().Single();
        IEnumerable<DependencyObject> Rows() => Enumerable.Range(0, output.Items.Count)
            .Select(output.ItemContainerGenerator.ContainerFromIndex).OfType<DependencyObject>();
        int Buttons() => Descendants(header).OfType<IconButton>().Count();
        var rows = Rows().Count();
        var buttons = Buttons();
        Console.WriteLine($"warmup-{strategy ?? "package"} hidden rows={rows} buttons={buttons}");
        if (rows != (strategy is "minimal" or "deferred" ? 0 : 7) || buttons != (strategy == "minimal" ? 0 : 11))
            throw new InvalidDataException();

        settings.HideWhenDeactivated = false;
        settings.WindowScreen = WindowScreenType.Primary;
        var vm = Get<MainWindowViewModel>();
        var top = BindingOperations.GetBindingBase(main, Window.TopProperty);
        var topmost = BindingOperations.GetBindingBase(main, Window.TopmostProperty);
        if (top == null || topmost == null) throw new InvalidDataException();
        foreach (var align in new[] { WindowAlignType.LeftTop, WindowAlignType.RightTop })
        {
            settings.WindowAlign = align;
            bool? ready = null;
            var animated = false;
            var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void CheckFrame(object? sender, EventArgs e)
            {
                if (!main.IsVisible) return;
                // 只在第一帧检查模板，防止后续帧补齐内容掩盖首次显示的问题。
                ready ??= input.ActualHeight > 0 && header.ActualHeight > 0 && Buttons() == 11 &&
                    Rows().Count(row => Descendants(row).OfType<Expander>().Any()) == 7;
                var moving = top != BindingOperations.GetBindingBase(main, Window.TopProperty);
                animated |= moving && main.Topmost;
                if (animated == SystemParameters.ClientAreaAnimation && !moving &&
                    topmost == BindingOperations.GetBindingBase(main, Window.TopmostProperty))
                    restored.TrySetResult();
            }
            CompositionTarget.Rendering += CheckFrame;
            try
            {
                await TestDesktop.ToggleAsync(main, Get<HotkeySettings>().OpenWindowHotkey.Key);
                await restored.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Idle();
            }
            finally { CompositionTarget.Rendering -= CheckFrame; }

            var screen = SystemParameters.WorkArea;
            var left = align == WindowAlignType.LeftTop ? screen.Left + 10 : screen.Right - main.ActualWidth - 10;
            Console.WriteLine($"warmup-{align} ready={ready} animated={animated} dx={main.Left - left:F2} dy={main.Top - screen.Top - 10:F2}");
            if (ready != true || !main.IsVisible || !double.IsFinite(main.Left) || !double.IsFinite(main.Top) ||
                Math.Abs(main.Left - left) > 1 || Math.Abs(main.Top - screen.Top - 10) > 1)
                throw new InvalidDataException();
            vm.Hide();
            await Idle();
            if (main.IsVisible) throw new InvalidDataException();
        }
    }
}
