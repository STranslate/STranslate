using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace STranslate.Core;

/// <summary>一次空闲期最多请求一次回收。窗口和后台任务共用同一段静默时间。</summary>
internal sealed class IdleMemoryReclaimer : IDisposable
{
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);
    internal const long ThresholdBytes = 150L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Func<bool> _confirmIdle;
    private readonly Func<long> _privateWorkingSet;
    private readonly Action _collect;
    private readonly ILogger _logger;
    private int _operations;
    private bool _visible = true;
    private bool _disposed;
    private long _version;
    private long? _idleSince;
    private long? _lastRequest;

    internal IdleMemoryReclaimer(ILogger logger, Func<bool> confirmIdle, TimeProvider? clock = null,
        Func<long>? privateWorkingSet = null, Action? collect = null)
    {
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _confirmIdle = confirmIdle;
        _privateWorkingSet = privateWorkingSet ?? ReadPrivateWorkingSet;
        _collect = collect ?? RequestCollection;
        _timer = _clock.CreateTimer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal void SetWindowsVisible(bool visible)
    {
        lock (_gate)
        {
            if (_disposed || _visible == visible) return;
            _visible = visible;
            Reschedule();
        }
    }

    internal IDisposable? BeginActivity()
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (++_operations == 1) Reschedule();
            return new Activity(this);
        }
    }

    private sealed class Activity(IdleMemoryReclaimer owner) : IDisposable
    {
        private IdleMemoryReclaimer? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndActivity();
    }

    private void EndActivity()
    {
        lock (_gate)
        {
            if (--_operations == 0 && !_disposed) Reschedule();
        }
    }

    private void Reschedule()
    {
        _version++;
        _idleSince = !_visible && _operations == 0 ? _clock.GetTimestamp() : null;
        _timer.Change(_idleSince is { } start ? Remaining(start, start) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan Remaining(long start, long now)
    {
        var delay = IdleDelay - _clock.GetElapsedTime(start, now);
        if (_lastRequest is not { } last) return delay;
        var cooldown = Cooldown - _clock.GetElapsedTime(last, now);
        return cooldown > delay ? cooldown : delay;
    }

    private void OnTimer(object? state)
    {
        try
        {
            long version;
            lock (_gate)
            {
                // Change 不能撤销已排队的回调，必须按最新空闲起点再次检查。
                if (_disposed || _idleSince is not { } start) return;
                var remaining = Remaining(start, _clock.GetTimestamp());
                if (remaining > TimeSpan.Zero)
                {
                    // 系统计时器按整毫秒截断，避免不足一毫秒时反复立即触发。
                    _timer.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
                    return;
                }
                _idleSince = null;
                version = _version;
            }

            // 查询进程及等待 UI 空闲均不持锁。用户唤起、重新隐藏或启动任务都会使旧请求失效。
            var bytes = _privateWorkingSet();
            if (bytes <= ThresholdBytes || !_confirmIdle()) return;
            lock (_gate)
            {
                if (_disposed || version != _version ||
                    GCSettings.LatencyMode is not (GCLatencyMode.Interactive or GCLatencyMode.Batch)) return;
                _lastRequest = _clock.GetTimestamp();
            }

            _collect();
            _logger.LogDebug("已请求空闲回收，回收前专用工作集为 {PrivateWorkingSet} 字节", bytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "跳过本次空闲内存回收");
        }
    }

    // 只在空闲时请求一次压缩并退还空闲托管页。此调用会暂停托管线程，不等待终结器或清空工作集。
    private static void RequestCollection() =>
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

    // 与 MemoryBaseline 使用同一指标。旧版系统取不到专用工作集时跳过回收。
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged,
            Pagefile, PeakPagefile, PrivateUsage, PrivateWorkingSet;
        public ulong SharedCommit;
    }

    [DllImport("kernel32.dll")]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx2 counters, uint size);

    private static long ReadPrivateWorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        var counters = new ProcessMemoryCountersEx2 { Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
        return K32GetProcessMemoryInfo(process.SafeHandle, ref counters, counters.Size)
            ? (long)counters.PrivateWorkingSet : 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
    }
}
