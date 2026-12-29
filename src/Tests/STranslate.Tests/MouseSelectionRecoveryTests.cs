using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Services;
using STranslate.ViewModels;
using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace STranslate.Tests;

public class MouseSelectionRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ListenerRestoredAfterLastRetryDeliversOnlyTheLatestMode(bool direct)
    {
        var hook = new FakeHook();
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.True(service.ApplyPersistentFeatures(!direct, direct));
        hook.Select();
        Assert.Equal([direct ? "icon" : "text"], received);
        received.Clear();

        hook.IsRunning = hook.Available = false;
        Assert.False(service.StartIncrementalCapture());
        // 首次切换和三次重试均失败。底层重建成功后不再手动应用设置。
        for (var i = 0; i < 4; i++)
            Assert.False(service.ApplyPersistentFeatures(direct, !direct));
        hook.IsRunning = hook.Available = true;
        hook.Select();
        Assert.Equal([direct ? "text" : "icon"], received);
    }

    [Fact]
    public void PersistentSettingsCanRestoreAStoppedListener()
    {
        var hook = new FakeHook();
        using var service = CreateService(hook, []);
        Assert.True(service.ApplyPersistentFeatures(false, true));
        hook.Stop();
        Assert.True(service.ApplyPersistentFeatures(false, true));
        Assert.Equal(2, hook.StartCount);
        Assert.True(hook.IsRunning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResumeCanRetryFailedStartupOnlyWhileStillRequested(bool disabled)
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.False(service.ApplyPersistentFeatures(true, false));
        if (disabled) service.ApplyPersistentFeatures(false, false);
        hook.Available = true;
        hook.Resume();
        hook.Resume();
        hook.Select();
        Assert.Equal(disabled ? 1 : 2, hook.StartCount);
        Assert.Equal(!disabled, hook.IsRunning);
        Assert.Equal(disabled ? [] : new[] { "text" }, received);
    }

    [Fact]
    public void DisablingDuringRestartCancelsOriginalRequestEvenAfterFailedReconfiguration()
    {
        var hook = new FakeHook();
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.True(service.ApplyPersistentFeatures(false, true));
        hook.IsRunning = hook.Available = false;
        Assert.False(service.StartIncrementalCapture());
        Assert.False(service.ApplyPersistentFeatures(true, false));
        Assert.True(hook.IsRequested);
        hook.Select();
        Assert.Empty(received);
        Assert.True(service.ApplyPersistentFeatures(false, false));
        Assert.False(hook.IsRequested);
        hook.Available = true;
        hook.Resume();
        hook.Select();
        Assert.False(hook.IsRunning);
        Assert.Equal(1, hook.StopCount);
        Assert.Empty(received);
    }

    [Fact]
    public async Task ColdStartRetriesOnceTheDesktopIsReady()
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.False(service.ApplyPersistentFeatures(true, true));
        hook.Available = true;
        await hook.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        hook.Select();
        Assert.Equal(["text"], received);
        Assert.Equal(2, hook.StartCount);
    }

    [Fact]
    public void IncrementalCaptureCanRestoreAPendingListenerWithoutStealingPersistentMode()
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.False(service.ApplyPersistentFeatures(false, true));
        hook.Available = true;
        Assert.True(service.StartIncrementalCapture());
        hook.Select();
        service.StopIncrementalCapture();
        Assert.True(hook.IsRunning);
        hook.Select();
        Assert.Equal(["incremental", "icon"], received);
        Assert.Equal(2, hook.StartCount);
    }

    [Fact]
    public void DisablingPersistentModeWhileIncrementalIsActiveStopsOnlyOnRelease()
    {
        var hook = new FakeHook();
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.True(service.StartIncrementalCapture());
        Assert.True(service.ApplyPersistentFeatures(true, false));
        Assert.True(service.ApplyPersistentFeatures(false, false));
        hook.Select();
        service.StopIncrementalCapture();
        hook.Resume();
        Assert.False(hook.IsRunning);
        Assert.Equal(["incremental"], received);
        Assert.Equal(1, hook.StopCount);
    }

    [Fact]
    public void FailedIncrementalCaptureAloneDoesNotCreateARequestForResume()
    {
        var hook = new FakeHook { Available = false };
        using var service = CreateService(hook, []);
        Assert.False(service.StartIncrementalCapture());
        hook.Available = true;
        service.StopIncrementalCapture();
        hook.Resume();
        Assert.False(hook.IsRunning);
        Assert.Equal(1, hook.StartCount);
    }

    [Fact]
    public async Task DisposeCancelsDelayedStartupAndResume()
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.False(service.ApplyPersistentFeatures(true, false));
        service.Dispose();
        hook.Available = true;
        hook.Resume();
        await Task.Delay(750);
        hook.Select();
        Assert.False(hook.IsRunning);
        Assert.Equal(1, hook.StartCount);
        Assert.Empty(received);
    }

    [Fact]
    public void FailedIncrementalKeyPressAndReleasePreserveExistingInput()
    {
        var hook = new FakeHook { Available = false };
        using var service = CreateService(hook, []);
        // 仅执行按键处理方法。故意不创建窗口，错误走入显示窗口分支时会直接失败。
        var model = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        void Set(string name, object value) => typeof(MainWindowViewModel)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, value);
        Set("_mouseSelectionService", service);
        Set("<Settings>k__BackingField", new Settings { IncrementalClearInput = true });
        Set("<InputText>k__BackingField", "保留原输入");

        model.OnIncKeyPressed();
        Assert.Equal("保留原输入", model.InputText);
        model.OnIncKeyReleased();
        Assert.Equal("保留原输入", model.InputText);
        Assert.Equal(1, hook.StartCount);
        Assert.False(hook.IsRequested);
    }

    [Fact]
    public void OldResumeCallbackCannotReviveAnAlreadyDisposedService()
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.False(service.ApplyPersistentFeatures(true, false));
        var resume = hook.SnapshotResumeHandler();
        service.Dispose();
        hook.Available = true;
        resume();
        Assert.False(hook.IsRunning);
        Assert.Equal(1, hook.StartCount);
        Assert.Empty(received);
    }

    [Fact]
    public void OldResumeCallbackUsesTheNewRequestAfterImmediateDisableAndReenable()
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        Assert.False(service.ApplyPersistentFeatures(true, false));
        var resume = hook.SnapshotResumeHandler();
        Assert.True(service.ApplyPersistentFeatures(false, false));
        hook.Available = true;
        Assert.True(service.ApplyPersistentFeatures(false, true));
        resume();
        hook.Select();
        Assert.Equal(2, hook.StartCount);
        Assert.Equal(["icon"], received);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundRetryDoesNotBlockSelectionState(bool resume)
    {
        var hook = new FakeHook { Available = false };
        var received = new List<string>();
        using var service = CreateService(hook, received);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = false;
        hook.BeforeRetry = () =>
        {
            entered.TrySetResult();
            timedOut = !release.Wait(TimeSpan.FromSeconds(2));
        };

        Assert.False(service.ApplyPersistentFeatures(false, true));
        hook.Available = true;
        var notification = resume ? Task.Run(hook.Resume) : Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // 受控安装尚未完成。选区事件必须能立即检查状态，且不能提前交付。
            hook.Select();
            Assert.False(timedOut, "读取选区状态被阻塞，直到模拟安装超时。");
            Assert.Empty(received);
        }
        finally
        {
            release.Set();
        }

        await notification.WaitAsync(TimeSpan.FromSeconds(5));
        await hook.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        hook.Select();
        Assert.Equal(["icon"], received);
        Assert.Equal(2, hook.StartCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightRetryCannotRestartAfterDisableOrDispose(bool dispose)
    {
        var hook = new FakeHook { Available = false };
        using var service = CreateService(hook, []);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.BeforeRetry = () =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        };

        Assert.False(service.ApplyPersistentFeatures(true, false));
        hook.Available = true;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = Task.Run(() =>
        {
            stopping.TrySetResult();
            if (dispose) service.Dispose();
            else Assert.True(service.ApplyPersistentFeatures(false, false));
        });
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.WhenAny(stop, Task.Delay(100));
        }
        finally
        {
            release.Set();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await hook.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        hook.Resume();
        Assert.Equal(2, hook.StartCount);
        Assert.Equal(1, hook.StopCount);
        Assert.False(hook.IsRunning);
        Assert.False(hook.IsRequested);
    }


    private static MouseSelectionService CreateService(FakeHook hook, List<string> received)
    {
        var service = new MouseSelectionService(hook, new Settings(), NullLogger<MouseSelectionService>.Instance,
            _ => Task.FromResult<string?>("text"));
        service.TextSelected += (_, text) => received.Add(text);
        service.IconRequested += (_, _) => received.Add("icon");
        service.IncrementalTextSelected += (_, _) => received.Add("incremental");
        return service;
    }

    private sealed class FakeHook : IMouseHookService
    {
        public event EventHandler<Point>? SelectionStarted;
        public event EventHandler<MouseSelectionCompletedEventArgs>? SelectionCompleted;
        public bool Available { get; set; } = true;
        public bool IsRunning { get; set; }
        public bool IsRequested { get; private set; }
        bool IMouseHookService.IsRequested => IsRequested;
        public Action? BeforeRetry { get; set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action? StartupRetryRequested;
        public Action SnapshotResumeHandler() => StartupRetryRequested ?? throw new InvalidOperationException();
        public void Resume() => StartupRetryRequested?.Invoke();

        public bool Start()
        {
            StartCount++;
            if (StartCount > 1) BeforeRetry?.Invoke();
            IsRunning = Available;
            if (IsRunning)
            {
                IsRequested = true;
                Started.TrySetResult();
            }
            return IsRunning;
        }

        public void Stop()
        {
            StopCount++;
            IsRequested = IsRunning = false;
        }

        public void Dispose() => Stop();
        public void Select()
        {
            SelectionStarted?.Invoke(this, new Point(10, 20));
            SelectionCompleted?.Invoke(this, new(new Point(90, 20)));
        }
    }
}
