using STranslate.Controls;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.Views;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MemoryBaseline;

internal sealed record RowCase(bool Shown, int Count, bool Replace)
{
    internal const int Rebuilds = 6;
    internal string Name => $"rows-{(Shown ? "after" : "before")}-{Count}-{(Replace ? "replace" : "refresh")}";
    internal static readonly RowCase[] All = (from shown in new[] { false, true }
                                              from count in new[] { 35, 7 }
                                              from replace in new[] { false, true }
                                              select new RowCase(shown, count, replace)).ToArray();
}

internal sealed partial class ScenarioRun
{
    private static async Task VerifyRowsAsync(MainWindow main, RowCase test)
    {
        var output = Descendants((DependencyObject)main.Content).OfType<OutputControl>().Single();
        // 单独构造 2.3 的满负载和启用项对照，不能用主窗口正常筛选后的行数代替 35 行。
        var services = Get<TranslateService>().Services;
        if (services.Count != 35 || output.IsLoaded || main.IsVisible) throw new InvalidDataException();
        output.ItemsSource = test.Count == 7 ? services.Where(s => s.IsEnabled).ToArray() : services;
        if (test.Shown)
        {
            main.Show();
            await Idle();
            if (!main.IsVisible || !output.IsLoaded) throw new InvalidDataException();
            main.Hide();
        }
        PrepareHiddenLayout(main);
        await Idle();
        if (output.IsLoaded != test.Shown) throw new InvalidDataException();
        var oldRows = new List<WeakReference>();
        var heap = await CollectRowsAsync();
        var allocated = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        for (var round = 0; round < RowCase.Rebuilds; round++)
        {
            Rebuild(main, output, test, oldRows);
            await Idle();
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        var delta = GC.GetTotalAllocatedBytes(true) - allocated;
        var after = await CollectRowsAsync();
        var retained = oldRows.Count(w => w.IsAlive);
        Console.WriteLine($"{test.Name} PID={Environment.ProcessId} retained={retained}/{oldRows.Count} " +
            $"heapBefore={heap} heapAfter={after} allocated={delta} elapsedMs={elapsed.TotalMilliseconds:F1}");
        if (retained != 0 || oldRows.Count != test.Count * RowCase.Rebuilds) throw new InvalidDataException();
        GC.KeepAlive(main);
    }

    // 避免局部变量跨越回收点。只跟踪已被替换的容器，仍在用的容器不计入分母。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Rebuild(MainWindow main, OutputControl output, RowCase test, List<WeakReference> oldRows)
    {
        FrameworkElement[] Containers()
        {
            if (output.Items.Count != test.Count || main.IsVisible) throw new InvalidDataException();
            return Enumerable.Range(0, test.Count).Select(i =>
                output.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement ?? throw new InvalidDataException()).ToArray();
        }

        var before = Containers();
        if (test.Replace)
            output.ItemsSource = output.Items.Cast<Service>().ToArray();
        else
            CollectionViewSource.GetDefaultView(output.ItemsSource).Refresh();
        PrepareHiddenLayout(main);
        var current = Containers();
        foreach (var row in before.Except(current))
            oldRows.Add(new WeakReference(row));
    }

    private static async Task<long> CollectRowsAsync()
    {
        await Idle();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        await Idle();
        GC.Collect();
        return GC.GetTotalMemory(false);
    }

    private static async Task VerifyRowAnimationsAsync(MainWindow main)
    {
        var output = Descendants((DependencyObject)main.Content).OfType<OutputControl>().Single();
        // 手动展开通常会触发重试。仅在隔离副本断开命令，固定使用本地测试文本。
        output.RetryCommand = null;
        main.Show();
        await Idle();
        var expander = Descendants(output).OfType<Expander>()
            .First(e => e.IsVisible && e.DataContext is Service { Plugin: ITranslatePlugin });
        var plugin = (ITranslatePlugin)((Service)expander.DataContext).Plugin;
        var site = (FrameworkElement)expander.Template.FindName("ExpandSite", expander);
        var panels = Descendants(expander).OfType<FrameworkElement>()
            .Where(e => ResultAnimation.GetTrigger(e) == ResultAnimationTrigger.Visibility).ToArray();
        var back = panels.Single(p => p.Name == "PART_TransBackPanel");
        var backActions = panels.Single(p => p != back && p.IsDescendantOf(back));
        var actions = panels.Single(p => p != back && p != backActions);
        if (expander.IsExpanded || back.IsVisible) throw new InvalidDataException();

        plugin.TransResult.Text = "sample";
        await CheckScaleAsync(1, site, actions);
        plugin.TransBackResult.Text = "back";
        await CheckScaleAsync(1, back, backActions);
        expander.IsExpanded = false;
        await CheckScaleAsync(0, site);
        expander.IsExpanded = true;
        await CheckScaleAsync(1, site);
        plugin.TransBackResult.Text = string.Empty;
        await Idle();
        if (back.IsVisible) throw new InvalidDataException();
        plugin.TransBackResult.Text = "again";
        await CheckScaleAsync(1, back, backActions);
        main.Hide();
        Console.WriteLine("结果自动展开、手动收起和展开、两次回译及工具栏的缩放检查通过。");
    }

    // 同时检查中间帧与终值，确保缩放没有退化成瞬时切换。
    private static async Task CheckScaleAsync(double target, params FrameworkElement[] elements)
    {
        var animated = new HashSet<FrameworkElement>();
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(15);
            foreach (var element in elements)
                if (element.IsVisible && element.LayoutTransform is ScaleTransform { ScaleY: > 0 and < 1 })
                    animated.Add(element);
            if (animated.Count == elements.Length &&
                elements.All(e => e.LayoutTransform is ScaleTransform scale && scale.ScaleY == target)) return;
        }
        throw new InvalidDataException();
    }
}
