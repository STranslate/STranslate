using System.Diagnostics;
using System.Windows;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    private InteractionStats? _interaction;

    private void MarkRender(string name) => Rendering.Mark(name, _closed.Count(w => w.IsAlive));

    private async Task RunRenderAsync()
    {
        if (scenario is "E1080" or "E4K")
        {
            await ImageAsync();
            await Idle();
            MarkRender("closed");
        }
        else
        {
            var rounds = scenario switch
            {
                "C20" => 20,
                "C50" => 50,
                _ => throw new ArgumentException(nameof(scenario))
            };
            for (var round = 1; round <= rounds; round++)
            {
                await SettingsAsync("C");
                await Idle();
                if (round is 1 or 5 || round % 10 == 0)
                    MarkRender($"settings{round}");
            }
        }

        await WaitIdleMinuteAsync(Stopwatch.GetTimestamp());
        MarkRender("idle60");
        if (scenario is "C20" or "C50")
        {
            CollectForDiagnostics();
            MarkRender("afterGc");
        }
        Rendering.Save(_interaction);
    }

    // 在独立桌面上使用正常的显示策略。其他窗口的 CompositionTarget.Rendering 不能证明目标窗已呈现。
    private static async Task ShowSettingsAsync(Window window)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRendered(object? sender, EventArgs args) => rendered.TrySetResult();
        window.ContentRendered += OnRendered;
        try
        {
            window.Show();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (!window.IsVisible) throw new InvalidOperationException();
        }
        finally
        {
            window.ContentRendered -= OnRendered;
        }
    }
}
