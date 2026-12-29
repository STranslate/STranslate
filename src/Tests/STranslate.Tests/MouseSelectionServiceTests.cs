using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Services;
using System.Drawing;

namespace STranslate.Tests;

// 探测必须在松手后 250 毫秒内启动。单独运行，避免其他测试占满工作线程。
[CollectionDefinition("Mouse selection timing", DisableParallelization = true)]
public sealed class MouseSelectionTimingCollection;

[Collection("Mouse selection timing")]
public partial class MouseSelectionServiceTests
{
    [Fact]
    public void MouseSelectionSettingsDefaultToDisabled()
    {
        var settings = new Settings();

        Assert.False(settings.IsMouseSelectionTranslationEnabled);
        Assert.False(settings.IsMouseSelectionIconEnabled);
        Assert.Null(typeof(Settings).GetProperty("IsMouseHook"));
        Assert.Null(typeof(Settings).GetProperty("ShowIconAfterMouseSelection"));
    }

    [Fact]
    public void GestureDetectorIgnoresClickAndMovementBelowSystemThreshold()
    {
        var detector = CreateGestureDetector();

        detector.OnLeftButtonDown(new Point(10, 10), timestamp: 100, isIBeam: true);
        detector.OnMouseMove(new Point(13, 13), isIBeam: true);

        Assert.False(detector.TryComplete(new Point(13, 13), isIBeam: true, out _));
    }

    [Fact]
    public void GestureDetectorAcceptsThresholdMovementWhenEitherEndpointUsesIBeam()
    {
        var detector = CreateGestureDetector();

        detector.OnLeftButtonDown(new Point(10, 10), timestamp: 100, isIBeam: false);
        detector.OnMouseMove(new Point(14, 10), isIBeam: false);

        Assert.True(detector.TryComplete(new Point(14, 10), isIBeam: true, out var completedPoint));
        Assert.Equal(new Point(14, 10), completedPoint);
        Assert.False(detector.TryComplete(completedPoint, isIBeam: true, out _));
    }

    [Fact]
    public void GestureDetectorAcceptsTextCursorObservedBetweenNonTextEndpoints()
    {
        var detector = CreateGestureDetector();

        detector.OnLeftButtonDown(new Point(20, 10), timestamp: 100, isIBeam: false);
        detector.OnMouseMove(new Point(18, 10), isIBeam: true);
        detector.OnMouseMove(new Point(10, 10), isIBeam: false);

        Assert.True(detector.TryComplete(new Point(10, 10), isIBeam: false, out _));
    }

    [Fact]
    public void GestureDetectorAcceptsDoubleClickOnText()
    {
        var detector = CreateGestureDetector();

        Assert.False(CompleteClick(detector, new Point(10, 10), 100, isIBeam: true));
        Assert.True(CompleteClick(detector, new Point(12, 11), 200, isIBeam: true, out var completedPoint));
        Assert.Equal(new Point(12, 11), completedPoint);
    }

    [Fact]
    public void GestureDetectorRejectsDoubleClickAfterSystemTimeout()
    {
        var detector = CreateGestureDetector();

        Assert.False(CompleteClick(detector, new Point(10, 10), 100, isIBeam: true));
        Assert.False(CompleteClick(detector, new Point(10, 10), 601, isIBeam: true));
    }

    [Fact]
    public void GestureDetectorRejectsDoubleClickOutsideSystemBounds()
    {
        var detector = CreateGestureDetector();

        Assert.False(CompleteClick(detector, new Point(10, 10), 100, isIBeam: true));
        Assert.False(CompleteClick(detector, new Point(15, 10), 200, isIBeam: true));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void GestureDetectorRequiresTextCursorDuringBothClicks(bool firstClickIBeam, bool secondClickIBeam)
    {
        var detector = CreateGestureDetector();

        Assert.False(CompleteClick(detector, new Point(10, 10), 100, firstClickIBeam));
        Assert.False(CompleteClick(detector, new Point(10, 10), 200, secondClickIBeam));
    }

    [Fact]
    public void GestureDetectorTreatsDragAfterClickAsSingleDragSelection()
    {
        var detector = CreateGestureDetector();

        Assert.False(CompleteClick(detector, new Point(10, 10), 100, isIBeam: true));
        detector.OnLeftButtonDown(new Point(10, 10), timestamp: 200, isIBeam: true);
        detector.OnMouseMove(new Point(20, 10), isIBeam: true);

        Assert.True(detector.TryComplete(new Point(20, 10), isIBeam: true, out _));
        Assert.False(CompleteClick(detector, new Point(20, 10), 300, isIBeam: true));
    }

    [Fact]
    public void GestureDetectorStartsNewSequenceAfterDoubleClick()
    {
        var detector = CreateGestureDetector();

        Assert.False(CompleteClick(detector, new Point(10, 10), 100, isIBeam: true));
        Assert.True(CompleteClick(detector, new Point(10, 10), 200, isIBeam: true));
        Assert.False(CompleteClick(detector, new Point(10, 10), 300, isIBeam: true));
    }

    [Fact]
    public void GestureDetectorHandlesTimestampWraparound()
    {
        var detector = CreateGestureDetector(doubleClickTime: 50);

        Assert.False(CompleteClick(detector, new Point(10, 10), uint.MaxValue - 10, isIBeam: true));
        Assert.True(CompleteClick(detector, new Point(10, 10), 20, isIBeam: true));
    }

    [Fact]
    public async Task DirectModeCapturesTextWithoutRequestingIcon()
    {
        var hook = new FakeMouseHookService();
        var selectedText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureCount = 0;
        using var service = CreateService(hook, new Settings(), _ =>
        {
            captureCount++;
            return Task.FromResult<string?>("selected");
        });
        var iconRequestCount = 0;
        service.TextSelected += (_, text) => selectedText.TrySetResult(text);
        service.IconRequested += (_, _) => iconRequestCount++;

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: false));
        hook.RaiseSelectionCompleted(new Point(20, 30));

        Assert.Equal("selected", await selectedText.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, captureCount);
        Assert.Equal(0, iconRequestCount);
    }

    [Fact]
    public async Task IconModeDefersTextCaptureUntilRequested()
    {
        var hook = new FakeMouseHookService();
        var captureCount = 0;
        using var service = CreateService(hook, new Settings(), _ =>
        {
            captureCount++;
            return Task.FromResult<string?>("selected");
        });
        Point? iconPoint = null;
        service.IconRequested += (_, point) => iconPoint = point;

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: true));
        hook.RaiseSelectionCompleted(new Point(20, 30));

        Assert.Equal(new Point(20, 30), iconPoint);
        Assert.Equal(0, captureCount);
        Assert.Equal("selected", await service.CaptureIconSelectedTextAsync());
        Assert.Equal(1, captureCount);
    }

    [Fact]
    public async Task DirectTranslationTakesPriorityWhenBothFeaturesAreEnabled()
    {
        var hook = new FakeMouseHookService();
        var selectedText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>("selected"));
        var iconRequestCount = 0;
        service.TextSelected += (_, text) => selectedText.TrySetResult(text);
        service.IconRequested += (_, _) => iconRequestCount++;

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: true));
        hook.RaiseSelectionCompleted(new Point(20, 30));

        Assert.Equal("selected", await selectedText.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, iconRequestCount);
    }

    [Fact]
    public void DisabledPersistentFeaturesDoNotStartHook()
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>(null));

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: false));

        Assert.Equal(0, hook.StartCount);
        Assert.False(hook.IsRunning);
    }

    [Fact]
    public void PersistentAndIncrementalConsumersShareHookLifetime()
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>(null));

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: false));
        Assert.True(service.StartIncrementalCapture());
        Assert.Equal(1, hook.StartCount);

        service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: false);
        Assert.Equal(0, hook.StopCount);

        service.StopIncrementalCapture();
        Assert.Equal(1, hook.StopCount);
    }

    [Fact]
    public void RepeatedFeatureUpdatesRemainIdempotent()
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>(null));

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: false));
        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: false));
        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: false));
        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: false));

        Assert.Equal(1, hook.StartCount);
        Assert.Equal(1, hook.StopCount);
    }

    [Fact]
    public void FailedHookStartDoesNotEnablePersistentFeatures()
    {
        var hook = new FakeMouseHookService { StartSucceeds = false };
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>(null));

        Assert.False(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: true));
        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: false));

        Assert.Equal(1, hook.StartCount);
        Assert.Equal(0, hook.StopCount);
    }

    [Fact]
    public async Task IncrementalCaptureTakesPriorityOverPersistentMode()
    {
        var hook = new FakeMouseHookService();
        var incrementalText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>("incremental"));
        var iconRequestCount = 0;
        service.IncrementalTextSelected += (_, text) => incrementalText.TrySetResult(text);
        service.IconRequested += (_, _) => iconRequestCount++;

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: true));
        Assert.True(service.StartIncrementalCapture());
        hook.RaiseSelectionCompleted(new Point(20, 30));

        Assert.Equal("incremental", await incrementalText.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, iconRequestCount);
    }

    [Fact]
    public void SwitchingFromBothFeaturesToIconOnlyRestoresIconWithoutRestartingHook()
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>(null));
        var dismissCount = 0;
        var iconRequestCount = 0;
        service.IconDismissRequested += (_, _) => dismissCount++;
        service.IconRequested += (_, _) => iconRequestCount++;

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: true));
        dismissCount = 0;
        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: true));
        hook.RaiseSelectionCompleted(new Point(20, 30));

        Assert.Equal(1, hook.StartCount);
        Assert.Equal(0, hook.StopCount);
        Assert.Equal(1, dismissCount);
        Assert.Equal(1, iconRequestCount);
    }

    [Fact]
    public void MouseDownIsRelayedWithoutDismissingIcon()
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>(null));
        Point? startedPoint = null;
        var dismissCount = 0;
        service.SelectionStarted += (_, point) => startedPoint = point;
        service.IconDismissRequested += (_, _) => dismissCount++;

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: true));
        dismissCount = 0;
        hook.RaiseSelectionStarted(new Point(12, 34));

        Assert.Equal(new Point(12, 34), startedPoint);
        Assert.Equal(0, dismissCount);
    }

    [Fact]
    public async Task IconCaptureIsDiscardedWhenDirectTranslationBecomesEnabled()
    {
        var hook = new FakeMouseHookService();
        var captureStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(hook, new Settings(), async _ =>
        {
            captureStarted.SetResult();
            await releaseCapture.Task;
            return "selected";
        });

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: false, iconEnabled: true));
        hook.RaiseSelectionCompleted(new Point(31, 32));
        var captureTask = service.CaptureIconSelectedTextAsync();
        await captureStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: true));
        releaseCapture.SetResult();

        Assert.Null(await captureTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void GestureDetectorReportsNonIBeamDragAndDoubleClickWithHasIBeamFalse()
    {
        var detector = CreateGestureDetector();

        detector.OnLeftButtonDown(new Point(10, 10), timestamp: 100, isIBeam: false);
        detector.OnMouseMove(new Point(20, 10), isIBeam: false);
        Assert.True(detector.TryComplete(new Point(20, 10), isIBeam: false, out var dragPoint, out var dragHasIBeam));
        Assert.Equal(new Point(20, 10), dragPoint);
        Assert.False(dragHasIBeam);

        detector.OnLeftButtonDown(new Point(10, 10), timestamp: 300, isIBeam: false);
        Assert.False(detector.TryComplete(new Point(10, 10), isIBeam: false, out _, out _));
        detector.OnLeftButtonDown(new Point(11, 10), timestamp: 400, isIBeam: false);
        Assert.True(detector.TryComplete(new Point(11, 10), isIBeam: false, out var dblPoint, out var dblHasIBeam));
        Assert.Equal(new Point(11, 10), dblPoint);
        Assert.False(dblHasIBeam);
    }

    [Fact]
    public async Task IconModeDefersBodyUntilOneMatchingClick()
    {
        var hook = new FakeMouseHookService();
        var calls = 0;
        var captureCount = 0;
        var icon = Ready();
        using var service = CreateService(hook, new Settings(), _ =>
        {
            captureCount++;
            return Task.FromResult<string?>("unrelated clipboard");
        }, (gesture, expected, _) =>
        {
            Assert.Equal(new Point(50, 60), gesture.Up);
            calls++;
            return Result(expected == null ? new(Proof) : new(Proof, "electron selected text"));
        });
        service.IconRequested += (_, point) => icon.TrySetResult(point);
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(50, 60), false);
        Assert.Equal(new Point(50, 60), await icon.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, calls);
        Assert.Equal("electron selected text", await service.CaptureIconSelectedTextAsync());
        Assert.Null(await service.CaptureIconSelectedTextAsync());
        Assert.Equal(2, calls);
        Assert.Equal(0, captureCount);
    }

    private static readonly SelectionProof Proof = new("original", new(1, 2, 3, 4), new(1, 2, 3, 4), 1);
    private static Task<SelectionMatch?> Result(SelectionMatch? value) => Task.FromResult(value);
    private static TaskCompletionSource<Point> Ready() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task IconModeIgnoresNonIBeamDragWhenUiaFindsNoText()
    {
        var hook = new FakeMouseHookService();
        var calls = 0;
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            (_, _, _) => { calls++; return Result(null); });
        var icons = 0;
        service.IconRequested += (_, _) => icons++;
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(80, 90), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, calls);
        Assert.Equal(0, icons);
    }

    [Fact]
    public async Task IconModeDropsStaleNonIBeamProbeResultAfterNewMouseDown()
    {
        var hook = new FakeMouseHookService();
        var wait = Ready();
        var began = Ready();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            async (g, _, _) => { began.SetResult(g.Up); await wait.Task; return new(Proof); });
        var icons = 0;
        service.IconRequested += (_, _) => icons++;
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(10, 20), false);
        await began.Task.WaitAsync(TimeSpan.FromSeconds(2));
        hook.RaiseSelectionStarted(new Point(30, 40));
        wait.SetResult(default);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, icons);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwentyOverlappingGesturesInspectOnlyFirstAndLast(bool lastHasText)
    {
        var hook = new FakeMouseHookService();
        var wait = Ready();
        var began = Ready();
        var inspected = new List<int>();
        var icons = new List<int>();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            async (g, _, _) =>
            {
                inspected.Add(g.Up.X);
                if (g.Up.X == 1) { began.SetResult(g.Up); await wait.Task; return new(Proof); }
                return lastHasText ? new(Proof) : null;
            });
        service.IconRequested += (_, point) => icons.Add(point.X);
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(1, 2), false);
        await began.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (int i = 2; i <= 20; i++)
        {
            hook.RaiseSelectionStarted(new Point(i, 1));
            hook.RaiseSelectionCompleted(new Point(i, 2), false);
        }
        wait.SetResult(default);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([1, 20], inspected);
        Assert.Equal(lastHasText ? new[] { 20 } : Array.Empty<int>(), icons);
    }

    [Fact]
    public async Task OptOutBeforeAndDuringProbeInvalidatesWorkEvenAfterOptIn()
    {
        var settings = new Settings { PreferUiaForSelectedText = false };
        var hook = new FakeMouseHookService();
        var wait = Ready();
        var began = Ready();
        var attempts = 0;
        var icons = 0;
        using var service = CreateService(hook, settings, _ => throw new InvalidOperationException(),
            async (g, _, _) => { attempts++; began.SetResult(g.Up); await wait.Task; return new(Proof); });
        service.IconRequested += (_, _) => icons++;
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(10, 20), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, attempts);
        settings.PreferUiaForSelectedText = true;
        hook.RaiseSelectionCompleted(new Point(30, 40), false);
        await began.Task.WaitAsync(TimeSpan.FromSeconds(2));
        settings.PreferUiaForSelectedText = false;
        settings.PreferUiaForSelectedText = true;
        wait.SetResult(default);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, attempts);
        Assert.Equal(0, icons);
    }

    [Fact]
    public async Task HiddenOrChangedSelectionCannotReadClipboardOrTranslateAnotherSource()
    {
        var hook = new FakeMouseHookService();
        var reads = 0;
        var clipboard = 0;
        using var service = CreateService(hook, new Settings(), _ => { clipboard++;return Task.FromResult<string?>("wrong"); },
            (_, expected, _) =>
            {
                if (expected == null) return Result(new(Proof));
                reads++;
                return Result(new(Proof with { Source = "another" }, "wrong"));
            });
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(1, 2), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        var id = service.CurrentIconId;
        Assert.NotEqual(0, id);
        service.DismissIcon(id);
        Assert.Null(await service.CaptureIconSelectedTextAsync(id));
        hook.RaiseSelectionCompleted(new Point(2, 2), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(await service.CaptureIconSelectedTextAsync(id));
        Assert.Null(await service.CaptureIconSelectedTextAsync());
        Assert.Equal(1, reads);
        Assert.Equal(0, clipboard);
    }

    [Fact]
    public async Task ProbeHonoursUserDeadlineAndDoesNotReleaseSlotUntilNativeCallExits()
    {
        var hook = new FakeMouseHookService();
        var began = Ready();
        var release = Ready();
        var calls = 0;
        var icons = 0;
        using var service = CreateService(hook, new Settings { SelectedTextFetchTimeoutMs = 100 },
            _ => throw new InvalidOperationException(), async (g, _, token) =>
            {
                if (++calls == 1)
                {
                    using var registration = token.Register(() => began.TrySetResult(g.Up));
                    await release.Task;
                }
                return new(Proof);
            });
        service.IconRequested += (_, _) => icons++;
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(1, 2), false);
        await began.Task.WaitAsync(TimeSpan.FromMilliseconds(600));
        hook.RaiseSelectionCompleted(new Point(2, 2), false);
        Assert.Equal(1, calls);
        release.SetResult(default);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, calls);
        Assert.Equal(1, icons);
    }

    [Fact]
    public async Task PendingGestureSurvivesInFlightClickAndStaleAnswerCannotTranslate()
    {
        var hook = new FakeMouseHookService();
        var entered = Ready();
        var finish = Ready();
        var icons = new List<int>();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            async (g, expected, _) =>
            {
                if (expected == null) return new(Proof);
                entered.SetResult(g.Up);
                await finish.Task;
                return new(Proof, "old capture");
            });
        service.IconRequested += (_, point) => icons.Add(point.X);
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(10, 20), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        var click = service.CaptureIconSelectedTextAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        hook.RaiseSelectionStarted(new Point(20, 30));
        hook.RaiseSelectionCompleted(new Point(40, 30), false);
        finish.SetResult(default);
        Assert.Null(await click.WaitAsync(TimeSpan.FromSeconds(2)));
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([10, 40], icons);
    }

    [Fact]
    public async Task ExcludedWindowsNeverProbeEvenWithTextCursor()
    {
        var hook = new FakeMouseHookService();
        var probes = 0;
        var icons = 0;
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            (_, _, _) => { probes++; return Result(new(Proof)); });
        service.IconRequested += (_, _) => icons++;
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseBlocked(true);
        hook.RaiseBlocked(false);
        await service.WhenIdle;
        Assert.Equal(0, probes);
        Assert.Equal(0, icons);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AutomaticModesIgnoreNonIBeamSelection(bool incremental, bool icon)
    {
        var hook = new FakeMouseHookService();
        var captureCount = 0;
        var probes = 0;
        using var service = CreateService(hook, new Settings(), _ =>
        {
            captureCount++;
            return Task.FromResult<string?>("should-not-run");
        }, (_, _, _) => { probes++; return Result(new(Proof)); });

        Assert.True(service.ApplyPersistentFeatures(directTranslationEnabled: true, iconEnabled: icon));
        if (incremental) Assert.True(service.StartIncrementalCapture());
        hook.RaiseSelectionCompleted(new Point(20, 30), hasIBeam: false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, service.CurrentIconId);

        Assert.Equal(0, captureCount);
        Assert.Equal(0, probes);
    }

    [Theory]
    [InlineData("blocked", true)]
    [InlineData("expired", true)]
    [InlineData("lateProbe", true)]
    [InlineData("otherWindow", false)]
    [InlineData("newSelection", false)]
    public async Task OnlyAnIgnoredGestureInTheSameWindowPreservesConfirmedClick(string gesture, bool keep)
    {
        var hook = new FakeMouseHookService();
        var wait = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var service = CreateService(hook, new Settings { PreferUiaForSelectedText = false }, _ =>
        {
            reads++;
            return wait.Task;
        });
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new(50, 20));
        var click = service.CaptureIconSelectedTextAsync();
        Assert.Equal(1, reads);
        hook.RaiseSelectionStarted(new(90, 5));
        var next = new MouseSelectionCompletedEventArgs(new(100, 5));
        hook.Dispatch(gesture switch
        {
            "blocked" => next with { Blocked = true, HasIBeam = false },
            "expired" => next with { ReleasedAt = Environment.TickCount64 - 6000 },
            "lateProbe" => next with { HasIBeam = false, ReleasedAt = Environment.TickCount64 - 300 },
            "otherWindow" => next with { Blocked = true, Window = 123 },
            "newSelection" => next,
            _ => throw new ArgumentOutOfRangeException(nameof(gesture))
        });
        wait.SetResult("confirmed");
        Assert.Equal(keep ? "confirmed" : null, await click.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(gesture == "newSelection", service.CurrentIconId != 0);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectedGestureStillClearsAnUnclickedIcon(bool blocked)
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException());
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new(50, 20));
        Assert.NotEqual(0, service.CurrentIconId);
        if (blocked) hook.RaiseBlocked(false);
        else hook.RaiseDelayedSelection(300);
        Assert.Equal(0, service.CurrentIconId);
    }

    [Fact]
    public async Task ConfirmedClickSurvivesIncidentalPointerInput()
    {
        var hook = new FakeMouseHookService();
        var wait = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = CreateService(hook, new Settings(), _ => wait.Task);
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(20, 30));
        var clicked = service.CaptureIconSelectedTextAsync();
        hook.RaiseSelectionStarted(new Point(50, 60));
        wait.SetResult("confirmed");
        Assert.Equal("confirmed", await clicked);
        Assert.Null(await service.CaptureIconSelectedTextAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostSourceCannotReadOrPublishInAutomaticModes(bool incremental)
    {
        var hook = new FakeMouseHookService();
        var reads = 0;
        var published = 0;
        using var service = CreateService(hook, new Settings(), _ =>
        {
            reads++;
            return Task.FromResult<string?>("wrong window");
        });
        service.TextSelected += (_, _) => published++;
        service.IncrementalTextSelected += (_, _) => published++;
        if (incremental) service.StartIncrementalCapture();
        else service.ApplyPersistentFeatures(true, false);
        hook.RaiseBlocked(true);
        await service.WhenIdle;
        Assert.Equal(0, reads);
        Assert.Equal(0, published);
    }

    [Fact]
    public async Task TimedOutNativeReadDoesNotPermanentlyBlockNewGestures()
    {
        var hook = new FakeMouseHookService();
        var stuck = new TaskCompletionSource<SelectionMatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var icons = new List<int>();
        var calls = 0;
        using var service = CreateService(hook, new Settings { SelectedTextFetchTimeoutMs = 80 },
            _ => throw new InvalidOperationException(),
            (g, _, _) => { calls++; return g.Up.X == 2 ? Result(new(Proof)) : stuck.Task; });
        service.ApplyPersistentFeatures(false, true);
        service.IconRequested += (_, p) => icons.Add(p.X);
        try
        {
            for (var i = 1; i <= 6; i++)
            {
                hook.RaiseSelectionCompleted(new Point(i, 2), false);
                await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
            }
            Assert.Equal(3, calls); // 两个未返回的底层调用已占满上限，不继续增加任务。
            Assert.Equal([2], icons);
        }
        finally { stuck.TrySetResult(new(Proof)); }
    }

    [Fact]
    public async Task SlowLiveSelectionAndClickCanCompleteWithinUserLimit()
    {
        var hook = new FakeMouseHookService();
        var calls = 0;
        var icons = 0;
        using var service = CreateService(hook, new Settings { SelectedTextFetchTimeoutMs = 500 },
            _ => throw new InvalidOperationException(), async (_, expected, token) =>
            {
                calls++;
                await Task.Delay(315, token);
                return new(Proof, expected != null ? "current" : null);
            });
        service.IconRequested += (_, _) => icons++;
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(10, 20), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, icons);
        Assert.Equal("current", await service.CaptureIconSelectedTextAsync());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task QuicklyFinishingNativeReadDoesNotNeedTheSpareSlot()
    {
        var hook = new FakeMouseHookService();
        var started = Ready();
        var release = Ready();
        var active = 0;
        var peak = 0;
        var icons = new List<int>();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            async (g, _, _) =>
            {
                var current = Interlocked.Increment(ref active);
                peak = Math.Max(peak, current);
                try
                {
                    if (g.Up.X == 1)
                    {
                        started.TrySetResult(g.Up);
                        await release.Task;
                    }
                    return new(Proof);
                }
                finally { Interlocked.Decrement(ref active); }
            });
        service.IconRequested += (_, point) => icons.Add(point.X);
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(1, 20), false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        hook.RaiseSelectionCompleted(new Point(2, 20), false);
        hook.RaiseSelectionCompleted(new Point(3, 20), false);
        // 模拟晚于常规探测启动、早于备用名额启用的返回。
        await Task.Delay(20);
        release.TrySetResult(default);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, peak);
        Assert.Equal(0, active);
        Assert.Equal([3], icons);
    }

    [Fact]
    public async Task SlowObsoleteReadCannotBlockItsSuccessorOrPublishLater()
    {
        var hook = new FakeMouseHookService();
        var entered = Ready();
        var newer = Ready();
        var stuck = new TaskCompletionSource<SelectionMatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var icons = new List<int>();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException(),
            (g, _, _) =>
            {
                if (g.Up.X == 1) { entered.TrySetResult(g.Up); return stuck.Task; }
                newer.TrySetResult(g.Up);
                return Result(new(Proof));
            });
        service.IconRequested += (_, point) => icons.Add(point.X);
        service.ApplyPersistentFeatures(false, true);
        try
        {
            hook.RaiseSelectionCompleted(new Point(1, 20), false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            hook.RaiseSelectionStarted(new Point(2, 20));
            hook.RaiseSelectionCompleted(new Point(2, 20), false);
            await newer.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
        }
        finally { stuck.TrySetResult(new(Proof)); }
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([2], icons);
    }

    [Fact]
    public async Task OldQueuedSelectionCannotStartEvenWhenUserLimitIsHigh()
    {
        var hook = new FakeMouseHookService();
        var calls = 0;
        using var service = CreateService(hook, new Settings { SelectedTextFetchTimeoutMs = 5000 },
            _ => throw new InvalidOperationException(), (_, _, _) => { calls++; return Result(new(Proof)); });
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseDelayedSelection(310);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, calls);
        Assert.Equal(0, service.CurrentIconId);
        hook.RaiseSelectionCompleted(new Point(10, 20), false);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, calls);
        Assert.NotEqual(0, service.CurrentIconId);
    }

    [Fact]
    public async Task SlowProbeCannotPublishAfterHardStopEvenWithLongClipboardTimeout()
    {
        var hook = new FakeMouseHookService();
        var calls = 0;
        var expired = Ready();
        var release = Ready();
        var returned = Ready();
        using var service = CreateService(hook, new Settings { SelectedTextFetchTimeoutMs = 5000 },
            _ => throw new InvalidOperationException(), async (g, _, token) =>
            {
                calls++;
                using var registration = token.Register(() => expired.TrySetResult(g.Up));
                await release.Task;
                returned.TrySetResult(g.Up);
                return new(Proof);
            });
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(10, 20), false);
        try
        {
            await expired.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally { release.TrySetResult(default); }
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, calls);
        Assert.Equal(0, service.CurrentIconId);
    }

    [Fact]
    public void DismissingAPreviewClearsTheVisibleIcon()
    {
        var hook = new FakeMouseHookService();
        using var service = CreateService(hook, new Settings(), _ => throw new InvalidOperationException());
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(1, 2));
        Assert.NotEqual(0, service.CurrentIconId);
        hook.DismissPreview();
        Assert.Equal(0, service.CurrentIconId);
    }

    [Fact]
    public async Task GestureCannotSwitchToDirectTranslationWhileAwaitingDispatch()
    {
        var hook = new FakeMouseHookService();
        var reads = 0;
        using var service = CreateService(hook, new Settings(), _ => { reads++; return Task.FromResult<string?>("old"); });
        service.ApplyPersistentFeatures(false, true);
        var previous = new MouseSelectionCompletedEventArgs(new Point(1, 2));
        service.ApplyPersistentFeatures(true, false);
        hook.Dispatch(previous);
        await service.WhenIdle;
        Assert.Equal(0, reads);
        hook.RaiseSelectionCompleted(new Point(3, 4));
        await service.WhenIdle;
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task OptInCannotReviveGesturePressedWhileDisabled()
    {
        var hook = new FakeMouseHookService();
        var settings = new Settings { PreferUiaForSelectedText = false };
        var reads = 0;
        using var service = CreateService(hook, settings, _ => throw new InvalidOperationException(),
            (_, _, _) => { reads++; return Result(new(Proof)); });
        service.ApplyPersistentFeatures(false, true);
        var old = new MouseSelectionCompletedEventArgs(new Point(1, 2), false);
        settings.PreferUiaForSelectedText = true;
        hook.Dispatch(old);
        await service.WhenIdle;
        Assert.Equal(0, reads);
        hook.RaiseSelectionCompleted(new Point(3, 4), false);
        await service.WhenIdle;
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task FailedIconCopyIsConsumedWithoutEscapingIntoTheUi()
    {
        var hook = new FakeMouseHookService();
        var reads = 0;
        using var service = CreateService(hook, new Settings(), _ =>
        {
            if (++reads == 1) throw new InvalidOperationException("copy denied");
            return Task.FromResult<string?>("fresh");
        });
        service.ApplyPersistentFeatures(false, true);
        hook.RaiseSelectionCompleted(new Point(20, 30));
        Assert.Null(await service.CaptureIconSelectedTextAsync());
        Assert.Null(await service.CaptureIconSelectedTextAsync());
        Assert.Equal(1, reads);
        hook.RaiseSelectionCompleted(new Point(24, 30));
        Assert.Equal("fresh", await service.CaptureIconSelectedTextAsync());
    }

    [Fact]
    public async Task IdenticalCoordinatesCannotTransferAnOldClickToANewerIcon()
    {
        var hook = new FakeMouseHookService();
        var requests = new List<MouseSelectionIconRequest>();
        var reads = 0;
        using var service = CreateService(hook, new Settings(), _ => Task.FromResult<string?>((++reads).ToString()));
        service.IconReady += (_, request) => requests.Add(request);
        service.ApplyPersistentFeatures(false, true);
        var point = new Point(20, 30);
        hook.RaiseSelectionCompleted(point);
        hook.RaiseSelectionCompleted(point);

        Assert.Equal(2, requests.Count);
        Assert.All(requests, request => Assert.Equal(point, request.Point));
        Assert.NotEqual(requests[0].Id, requests[1].Id);
        service.DismissIcon(requests[0].Id);
        Assert.Null(await service.CaptureIconSelectedTextAsync(requests[0].Id));
        Assert.Equal("1", await service.CaptureIconSelectedTextAsync(requests[1].Id));
        Assert.Null(await service.CaptureIconSelectedTextAsync(requests[1].Id));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StoppingCaptureDropsInFlightAndWaitingSelections(bool incremental, bool restart)
    {
        var hook = new FakeMouseHookService();
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var received = new System.Collections.Concurrent.ConcurrentQueue<(bool Incremental, string Text)>();
        using var service = CreateService(hook, new Settings(), _ =>
            Interlocked.Increment(ref reads) == 1 ? first.Task : Task.FromResult<string?>("C"));
        service.TextSelected += (_, value) => received.Enqueue((false, value));
        service.IncrementalTextSelected += (_, value) => received.Enqueue((true, value));

        void Enable(bool enabled)
        {
            if (!incremental) Assert.True(service.ApplyPersistentFeatures(enabled, false));
            else if (enabled) Assert.True(service.StartIncrementalCapture());
            else service.StopIncrementalCapture();
        }

        void Select(int x)
        {
            hook.RaiseSelectionStarted(new(x, 26));
            hook.RaiseSelectionCompleted(new(x + 50, 26));
        }

        Enable(true);
        Select(10);
        Select(20);
        Assert.Equal(1, reads);
        Assert.Empty(received);
        Enable(false);
        Assert.False(hook.IsRunning);
        if (restart)
        {
            Enable(true);
            Select(10);
        }

        // 模拟底层读取不响应取消，直到新会话开始后才返回。
        first.SetResult("A");
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(restart ? 2 : 1, reads);
        if (restart) Assert.Equal((incremental, "C"), Assert.Single(received));
        else Assert.Empty(received);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("release")]
    [InlineData("switch")]
    [InlineData("preference")]
    [InlineData("dispose")]
    public async Task InvalidatingCaptureCancelsReaderAndSemaphoreWait(string change)
    {
        var hook = new FakeMouseHookService();
        var settings = new Settings();
        var reads = 0;
        CancellationToken observed = default;
        using var service = new MouseSelectionService(hook, settings, NullLogger<MouseSelectionService>.Instance,
            async (_, cancellation) =>
            {
                Interlocked.Increment(ref reads);
                observed = cancellation;
                await Task.Delay(Timeout.Infinite, cancellation);
                return "unreachable";
            }, null);

        if (change == "release") Assert.True(service.StartIncrementalCapture());
        else Assert.True(service.ApplyPersistentFeatures(true, false));
        hook.RaiseSelectionCompleted(new(1, 2));
        hook.RaiseSelectionCompleted(new(3, 4));
        Assert.Equal(1, reads);
        Assert.False(observed.IsCancellationRequested);
        switch (change)
        {
            case "disable": Assert.True(service.ApplyPersistentFeatures(false, false)); break;
            case "release": service.StopIncrementalCapture(); break;
            case "switch": Assert.True(service.StartIncrementalCapture()); break;
            case "preference": settings.PreferUiaForSelectedText = false; break;
            case "dispose": service.Dispose(); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        Assert.True(observed.IsCancellationRequested);
        await service.WhenIdle.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, reads);
    }

    private static MouseSelectionService CreateService(
        IMouseHookService hook,
        Settings settings,
        Func<int, Task<string?>> getSelectedTextAsync,
        Func<SelectionGesture, SelectionProof?, CancellationToken, Task<SelectionMatch?>>? probeSelectedTextAtPointAsync = null) =>
        new(hook, settings, NullLogger<MouseSelectionService>.Instance, getSelectedTextAsync, probeSelectedTextAtPointAsync);

    private static MouseSelectionGestureDetector CreateGestureDetector(uint doubleClickTime = 500) =>
        new(4, 4, 8, 8, doubleClickTime);

    private static bool CompleteClick(
        MouseSelectionGestureDetector detector,
        Point point,
        uint timestamp,
        bool isIBeam) =>
        CompleteClick(detector, point, timestamp, isIBeam, out _);

    private static bool CompleteClick(
        MouseSelectionGestureDetector detector,
        Point point,
        uint timestamp,
        bool isIBeam,
        out Point completedPoint)
    {
        detector.OnLeftButtonDown(point, timestamp, isIBeam);
        return detector.TryComplete(point, isIBeam, out completedPoint);
    }

    private sealed class FakeMouseHookService : IMouseHookService
    {
        public event EventHandler<Point>? SelectionStarted;
        public event EventHandler<MouseSelectionCompletedEventArgs>? SelectionCompleted;

        public nint IconWindow { get; set; }
        public bool IsRunning { get; private set; }
        public bool StartSucceeds { get; set; } = true;
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public bool Start()
        {
            StartCount++;
            IsRunning = StartSucceeds;
            return StartSucceeds;
        }

        public void Stop()
        {
            StopCount++;
            IsRunning = false;
        }

        public event EventHandler? PreviewCanceled;
        public void DismissPreview() => PreviewCanceled?.Invoke(this, EventArgs.Empty);
        public void Dispatch(MouseSelectionCompletedEventArgs args) => SelectionCompleted?.Invoke(this, args);

        public void RaiseDelayedSelection(int age) =>
            SelectionCompleted?.Invoke(this, new MouseSelectionCompletedEventArgs(new Point(10, 20), false)
            {
                ReleasedAt = Environment.TickCount64 - age
            });

        public void RaiseBlocked(bool hasIBeam) =>
            SelectionCompleted?.Invoke(this, new MouseSelectionCompletedEventArgs(new Point(10, 20), hasIBeam) { Blocked = true });

        public void RaiseSelectionStarted(Point point) => SelectionStarted?.Invoke(this, point);

        public void RaiseSelectionCompleted(Point point, bool hasIBeam = true) =>
            SelectionCompleted?.Invoke(this, new MouseSelectionCompletedEventArgs(point, hasIBeam));

        public void Dispose() => Stop();
    }
}
