using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Helpers;
using System.Windows;

namespace STranslate.Tests;

[Collection("WPF UI")]
public sealed class IdleMemoryReclaimerTests
{
    private readonly ManualClock _clock = new();
    private int _requests;
    private int _reads;
    private long _bytes = 150L * 1024 * 1024 + 1;

    private IdleMemoryReclaimer Create(Func<bool>? confirm = null, Func<long>? read = null) =>
        new(NullLogger.Instance, confirm ?? (() => true), _clock,
            read ?? (() => { _reads++; return _bytes; }), () => _requests++);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(150 * 1024 * 1024 - 1, 0)]
    [InlineData(150 * 1024 * 1024, 0)]
    [InlineData(150 * 1024 * 1024 + 1, 1)]
    public void ChecksPrivateWorkingSetOncePerIdlePeriod(long bytes, int expected)
    {
        _bytes = bytes;
        using var service = Create();
        _clock.Advance(600);
        Assert.Equal(0, _reads);
        service.SetWindowsVisible(false);
        _clock.Advance(59);
        _clock.FireQueued();
        Assert.Equal(0, _reads);
        _clock.Advance(1);
        Assert.Equal(expected, _requests);
        service.SetWindowsVisible(false);
        _clock.FireQueued();
        _clock.Advance(600);
        Assert.Equal(1, _reads);
        Assert.Equal(expected, _requests);
    }

    [Fact]
    public void ShowingAndHidingAgainInvalidatesAlreadyQueuedCallback()
    {
        using var service = Create();
        service.SetWindowsVisible(false);
        _clock.Advance(59);
        service.SetWindowsVisible(true);
        _clock.Advance(90);
        _clock.FireQueued();
        service.SetWindowsVisible(false);
        _clock.Advance(1);
        _clock.FireQueued();
        _clock.Advance(58);
        Assert.Equal(0, _reads);
        _clock.Advance(1);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public void WaitsForLastOperationEvenWhenWindowsAreHiddenAndWorkIsCancelled()
    {
        using var service = Create();
        service.SetWindowsVisible(false);
        _clock.Advance(59);
        var first = service.BeginActivity();
        using (service.BeginActivity())
        {
            first!.Dispose();
            first.Dispose();
            service.SetWindowsVisible(true);
            service.SetWindowsVisible(false);
            _clock.Advance(600);
            _clock.FireQueued();
        }
        _clock.Advance(59);
        Assert.Throws<OperationCanceledException>(() =>
        {
            using var operation = service.BeginActivity();
            new CancellationToken(canceled: true).ThrowIfCancellationRequested();
        });
        _clock.Advance(59);
        Assert.Equal(0, _reads);
        _clock.Advance(1);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public void RespectsBothCooldownAndIdleDelayAndDoesNotChargeSkippedChecks()
    {
        using var service = Create();
        service.SetWindowsVisible(false);
        _bytes = 0;
        _clock.Advance(60);
        _bytes = long.MaxValue;
        service.BeginActivity()!.Dispose();
        _clock.Advance(60);
        Assert.Equal(1, _requests);

        service.BeginActivity()!.Dispose();
        _clock.Advance(299);
        _clock.FireQueued();
        Assert.Equal(1, _requests);
        _clock.Advance(1);
        Assert.Equal(2, _requests);

        _clock.Advance(290);
        service.BeginActivity()!.Dispose();
        _clock.Advance(59);
        Assert.Equal(2, _requests);
        _clock.Advance(1);
        Assert.Equal(3, _requests);
    }

    [Fact]
    public void ActivityStartingAndFinishingDuringUiConfirmationCancelsStaleRequest()
    {
        Action? interrupt = null;
        using var service = Create(() => { interrupt?.Invoke(); return true; });
        interrupt = () => service.BeginActivity()!.Dispose();
        service.SetWindowsVisible(false);
        _clock.Advance(60);
        Assert.Equal(0, _requests);
        interrupt = null;
        _clock.Advance(60);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public async Task WindowCanReopenWhileTimerWaitsForUiThread()
    {
        var confirming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var service = Create(() =>
        {
            confirming.TrySetResult();
            return release.Wait(TimeSpan.FromSeconds(10));
        });
        service.SetWindowsVisible(false);
        var callback = Task.Run(() => _clock.Advance(60));
        try
        {
            await confirming.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() => service.SetWindowsVisible(true)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await callback;
        }
        Assert.Equal(0, _requests);
        _clock.Advance(600);
        Assert.Equal(1, _reads);
    }

    [Fact]
    public void FailedMemoryReadAndBusyUiSkipCollectionWithoutBreakingNextIdlePeriod()
    {
        var ready = false;
        using var service = Create(() => ready,
            () => ++_reads == 1 ? throw new InvalidOperationException() : _bytes);
        service.SetWindowsVisible(false);
        _clock.Advance(60);
        service.BeginActivity()!.Dispose();
        _clock.Advance(60);
        Assert.Equal(0, _requests);
        ready = true;
        service.BeginActivity()!.Dispose();
        _clock.Advance(60);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public void ShutdownInvalidatesInFlightCallback()
    {
        Action? shutdown = null;
        using var service = Create(() => { shutdown!(); return true; });
        shutdown = service.Dispose;
        service.SetWindowsVisible(false);
        _clock.Advance(60);
        Assert.Equal(0, _requests);
        Assert.True(_clock.Disposed);
        Assert.Null(service.BeginActivity());
        _clock.FireQueued();
        Assert.Equal(1, _reads);
    }

    [Fact]
    public void ActivityMayFinishAfterShutdownWithoutRestartingTimer()
    {
        using var service = Create();
        service.SetWindowsVisible(false);
        var operation = service.BeginActivity();
        service.Dispose();
        operation!.Dispose();
        _clock.Advance(60);
        _clock.FireQueued();
        Assert.Equal(0, _reads);
    }

    [Fact]
    public void VisibleNonActivatingWindowBlocksCollectionButHiddenWindowAndTopStripDoNot()
    {
        WpfUiCollection.Run(() =>
        {
            var pin = new Window();
            var strip = new TopEdgeAutoHideController.StripWindow();
            try
            {
                foreach (var window in new Window[] { pin, strip })
                {
                    window.ShowActivated = window.ShowInTaskbar = false;
                    window.WindowStyle = WindowStyle.None;
                    window.Opacity = 0;
                    window.Width = window.Height = 1;
                    window.Show();
                }
                Assert.True(App.BlocksIdleReclamation(pin));
                Assert.True(strip.IsVisible);
                Assert.False(App.BlocksIdleReclamation(strip));
                pin.Hide();
                Assert.False(App.BlocksIdleReclamation(pin));
            }
            finally
            {
                pin.Close();
                strip.Close();
            }
        });
    }

    // 模拟单次计时器以及 Change / Dispose 前已入队的回调，不依赖真实等待和进程 GC。
    private sealed class ManualClock : TimeProvider, ITimer
    {
        private TimerCallback _callback = null!;
        private object? _state;
        private long _ticks;
        private long? _due;
        public bool Disposed { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (_callback, _state) = (callback, state);
            Change(dueTime, period);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (period != Timeout.InfiniteTimeSpan) throw new InvalidOperationException();
            _due = dueTime == Timeout.InfiniteTimeSpan ? null : _ticks + dueTime.Ticks;
            return true;
        }

        public void Advance(int seconds)
        {
            _ticks += TimeSpan.FromSeconds(seconds).Ticks;
            if (_due <= _ticks)
            {
                _due = null;
                FireQueued();
            }
        }

        public void FireQueued() => _callback(_state);
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
