using STranslate.Controls;
using STranslate.Core;
using STranslate.Views;
using STranslate.Views.Pages;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MemoryBaseline;

internal sealed record InteractionStats(double ScrollMs, double ScrollCpuMs, int ScrollFrames,
    double ScrollMaxGapMs, double ScrollDistance, double AnimationMs, double AnimationCpuMs,
    int AnimationFrames, double AnimationMaxGapMs);

internal static class RenderInteraction
{
    internal const int ScrollSteps = 12;

    internal static async Task<InteractionStats> MeasureAsync(SettingsWindow window)
    {
        if (window.FindName("RootFrame") is not ContentControl { Content: TranslatePage page } ||
            page.ViewModel.SelectedItem?.MetaData is not { IsPrePlugin: true, AssemblyName: "STranslate.Plugin.Translate.DeepL" } ||
            page.FindName("ServicePanel") is not ServicePanel panel || !ReferenceEquals(panel.SelectedItem, page.ViewModel.SelectedItem) ||
            Utilities.FindVisualChild<ScrollViewer>(panel) is not { IsVisible: true, ViewportHeight: > 0 } viewer ||
            viewer.TemplatedParent != panel || Window.GetWindow(viewer) != window)
            throw new InvalidOperationException("未找到当前设置窗口中选中 DeepL 的翻译服务列表。");

        // 从选中项所在位置向较远的一端滚动，再按原路返回。每次看到目标偏移才发下一条命令。
        const int steps = ScrollSteps;
        var origin = viewer.VerticalOffset;
        var end = origin < viewer.ScrollableHeight / 2 ? viewer.ScrollableHeight : 0;
        var stride = (end - origin) / steps;
        if (Math.Abs(stride) < 1)
            throw new InvalidOperationException("服务列表的可滚动距离不足。");

        var step = 0;
        var previous = origin;
        var target = origin;
        var distance = 0d;
        void Scroll()
        {
            step++;
            target = origin + stride * Math.Min(step, 2 * steps - step);
            viewer.ScrollToVerticalOffset(target);
        }

        bool OnScrollFrame()
        {
            var offset = viewer.VerticalOffset;
            if (offset == previous || Math.Abs(offset - target) >= 1) return false;
            distance += Math.Abs(offset - previous);
            previous = offset;
            if (step == 2 * steps) return true;
            Scroll();
            return false;
        }

        using var process = Process.GetCurrentProcess();
        var opacity = panel.Opacity;
        if (DependencyPropertyHelper.GetValueSource(panel, UIElement.OpacityProperty).IsAnimated || opacity <= 0)
            throw new InvalidOperationException("服务列表不透明度尚未稳定。");

        try
        {
            var scroll = await CaptureAsync(process, Scroll, OnScrollFrame);
            var animation = new DoubleAnimation(opacity, opacity * 0.6, TimeSpan.FromMilliseconds(150)) { AutoReverse = true };
            var clock = animation.CreateClock();
            var changed = false;
            var fade = await CaptureAsync(process, () => panel.ApplyAnimationClock(UIElement.OpacityProperty, clock), () =>
            {
                changed |= panel.Opacity < opacity;
                return clock.CurrentState == ClockState.Filling;
            });
            if (!changed || !viewer.IsVisible || Math.Abs(viewer.VerticalOffset - origin) >= 1)
                throw new InvalidOperationException("服务列表未呈现动画或未返回原滚动位置。");

            return new(scroll.Ms, scroll.CpuMs, scroll.Frames, scroll.MaxGapMs, distance,
                fade.Ms, fade.CpuMs, fade.Frames, fade.MaxGapMs);
        }
        finally
        {
            panel.ApplyAnimationClock(UIElement.OpacityProperty, null);
            if (viewer.VerticalOffset != origin) viewer.ScrollToVerticalOffset(origin);
        }
    }

    private static async Task<(double Ms, double CpuMs, int Frames, double MaxGapMs)> CaptureAsync(
        Process process, Action start, Func<bool> onFrame)
    {
        var done = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        var last = 0d;
        var maxGap = 0d;
        TimeSpan? previous = null;
        var cpu = process.TotalProcessorTime;
        var timer = Stopwatch.StartNew();
        void Rendered(object? sender, EventArgs args)
        {
            // 同一 WPF 帧可能重复回调。帧间隔用实测时间，排除命令到首帧的等待。
            var time = ((RenderingEventArgs)args).RenderingTime;
            if (done.Task.IsCompleted || previous == time) return;
            previous = time;
            var now = timer.Elapsed.TotalMilliseconds;
            if (frames++ > 0) maxGap = Math.Max(maxGap, now - last);
            last = now;
            if (onFrame()) done.TrySetResult((process.TotalProcessorTime - cpu).TotalMilliseconds);
        }

        CompositionTarget.Rendering += Rendered;
        try
        {
            start();
            var cpuMs = await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return (last, cpuMs, frames, maxGap);
        }
        finally
        {
            CompositionTarget.Rendering -= Rendered;
        }
    }
}
