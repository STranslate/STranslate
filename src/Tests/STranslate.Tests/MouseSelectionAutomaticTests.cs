using STranslate.Core;
using STranslate.Services;
using System.Drawing;

namespace STranslate.Tests;

public partial class MouseSelectionServiceTests
{
    // 第一次读取由测试控制完成时机，后续读取立即返回当前选区。
    private sealed class AutomaticSelection : IDisposable
    {
        private readonly bool _incremental;
        internal readonly FakeMouseHookService Hook = new();
        internal readonly Settings Settings = new();
        internal readonly TaskCompletionSource<string?> First;
        internal readonly List<string> Received = [];
        private readonly List<string> _unexpected = [];
        internal readonly MouseSelectionService Service;
        internal int Reads;

        internal AutomaticSelection(bool incremental, string next = "B", bool inline = false)
        {
            _incremental = incremental;
            First = new(inline ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously);
            Service = CreateService(Hook, Settings, _ => ++Reads == 1 ? First.Task : Task.FromResult<string?>(next));
            Service.TextSelected += (_, text) => (incremental ? _unexpected : Received).Add(text);
            Service.IncrementalTextSelected += (_, text) => (incremental ? Received : _unexpected).Add(text);
            Enable(true);
        }

        internal void Enable(bool on)
        {
            if (!_incremental) Assert.True(Service.ApplyPersistentFeatures(on, false));
            else if (on) Assert.True(Service.StartIncrementalCapture());
            else Service.StopIncrementalCapture();
        }

        internal void Press(int x) => Hook.RaiseSelectionStarted(new Point(x, 10));
        internal void Select(int x, bool hasIBeam = true) => Hook.RaiseSelectionCompleted(new Point(x, 10), hasIBeam);
        internal async Task WaitForIdleAsync()
        {
            await Service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Empty(_unexpected);
        }

        public void Dispose() => Service.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingOffAndOnCannotLeakAnOldCapture(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental, "fresh");
        selection.Select(1);
        selection.Select(3);
        selection.Enable(false);
        selection.Enable(true);
        selection.Select(5);
        selection.First.SetResult("old");
        await selection.WaitForIdleAsync();
        Assert.Equal(2, selection.Reads);
        Assert.Equal(["fresh"], selection.Received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueueDoesNotReadTheNewestSelectionTwice(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental, "C");
        for (int i = 0; i < 3; i++) selection.Select(i);
        selection.First.SetResult("A");
        await selection.WaitForIdleAsync();
        Assert.Equal(["A", "C"], selection.Received);
        Assert.Equal(2, selection.Reads);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AnUnconfirmedPressCannotSupplyTheQueuedSelection(bool incremental, bool released)
    {
        using var selection = new AutomaticSelection(incremental, "unrelated");
        selection.Select(10);
        selection.Select(30);
        selection.Press(42);
        if (released) selection.Select(55, false);
        selection.First.SetResult("unrelated");
        await selection.WaitForIdleAsync();
        Assert.Equal(1, selection.Reads);
        Assert.Empty(selection.Received);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameTextInOverlappingReadsIsPublishedOnceAndCanBeSelectedAgain(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental, "same");
        selection.Select(10);
        selection.Select(20);
        selection.First.SetResult("same");
        await selection.WaitForIdleAsync();
        Assert.Equal(["same"], selection.Received);
        selection.Select(20);
        await selection.WaitForIdleAsync();
        Assert.Equal(["same", "same"], selection.Received);
        Assert.Equal(3, selection.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DismissingAPreviewDoesNotCancelAnAutomaticCapture(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental);
        selection.Select(1);
        selection.Press(2);
        selection.Select(3);
        selection.Hook.DismissPreview();
        selection.First.SetResult("A");
        await selection.WaitForIdleAsync();
        Assert.Equal(["A", "B"], selection.Received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompletedReadIsKeptWhenTheNextPressPrecedesItsContinuation(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental);
        selection.Settings.SelectedTextFetchTimeoutMs = 100;
        selection.Select(1);
        Assert.Equal(1, selection.Reads);
        selection.First.SetResult("A");
        selection.Press(2);
        await selection.WaitForIdleAsync();
        Assert.Equal(["A"], selection.Received);
        selection.Select(3);
        await selection.WaitForIdleAsync();
        Assert.Equal(["A", "B"], selection.Received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResultDuringNextPressWaitsForAValidRelease(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental, inline: true);
        selection.Select(1);
        selection.Press(2);
        selection.First.SetResult("A");
        Assert.Empty(selection.Received);
        Assert.False(selection.Service.WhenIdle.IsCompleted);
        selection.Select(3);
        await selection.WaitForIdleAsync();
        Assert.Equal(["A", "B"], selection.Received);
        Assert.Equal(2, selection.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondPressCannotConfirmAnUnrelatedEarlierPress(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental);
        selection.Select(1);
        selection.Press(2);
        selection.Press(3);
        selection.Select(4);
        selection.First.SetResult("unconfirmed");
        await selection.WaitForIdleAsync();
        Assert.Equal(2, selection.Reads);
        Assert.Equal(["B"], selection.Received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreferenceChangesInvalidateBothActiveAndQueuedReads(bool incremental)
    {
        using var selection = new AutomaticSelection(incremental);
        selection.Select(1);
        selection.Select(2);
        selection.Settings.PreferUiaForSelectedText = false;
        selection.Settings.PreferUiaForSelectedText = true;
        selection.First.SetResult("old");
        await selection.WaitForIdleAsync();
        Assert.Empty(selection.Received);
        Assert.Equal(1, selection.Reads);
        selection.Select(3);
        await selection.WaitForIdleAsync();
        Assert.Equal(["B"], selection.Received);
    }

    [Fact]
    public async Task DisposeInvalidatesBothActiveAndQueuedReads()
    {
        using var selection = new AutomaticSelection(false);
        selection.Select(1);
        selection.Select(2);
        selection.Service.Dispose();
        selection.First.SetResult("old");
        await selection.WaitForIdleAsync();
        Assert.Empty(selection.Received);
        Assert.Equal(1, selection.Reads);
    }

    [Fact]
    public async Task FailedReadDoesNotDiscardTheLatestValidSelection()
    {
        using var selection = new AutomaticSelection(false);
        selection.Select(1);
        selection.Select(2);
        selection.First.SetException(new InvalidOperationException("copy denied"));
        await selection.WaitForIdleAsync();
        Assert.Equal(2, selection.Reads);
        Assert.Equal(["B"], selection.Received);
    }
}
