using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using System.IO;
using System.Runtime.InteropServices;

namespace MemoryBaseline;

internal static class WprVirtualMemory
{
    public static void Analyze(string reportPath, string etlPath, TextWriter output,
        Action<string, ulong, ulong, string>? observeLive = null)
    {
        var report = ScenarioReport.Read(reportPath);
        report.Validate();
        if (report.Mode is not ("native" or "va") || report.Pid <= 0) throw new InvalidDataException();
        var capture = new Capture(report.Pid, report.ClockFrequency,
            report.Points.Select(p => (p.Name, p.Timestamp)).ToArray());
        using var trace = new ETWTraceEventSource(etlPath);
        var kernel = trace.Kernel;
        kernel.EventTraceHeader += e => capture.Header(Time(e), e.ReservedFlags, e.PerfFreq,
            e.EndTime.ToUniversalTime() - e.StartTime.ToUniversalTime(), e.EventsLost, e.BuffersLost);
        kernel.ProcessStart += e =>
        {
            if (e.ProcessID == report.Pid)
                capture.Start(Time(e), e.KernelImageFileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                    e.CommandLine.Contains($"MemoryBaseline.dll --scenario {report.Mode} {report.Scenario} ", StringComparison.Ordinal));
        };
        kernel.ProcessStop += e =>
        {
            if (e.ProcessID == report.Pid) capture.Stop(Time(e));
        };
        kernel.ImageLoad += e =>
        {
            if (e.ProcessID == report.Pid) capture.Image(Time(e), e.ImageBase, e.ImageSize, e.FileName);
        };
        kernel.ImageUnload += e =>
        {
            if (e.ProcessID == report.Pid) capture.Image(Time(e), e.ImageBase, 0, "");
        };
        kernel.VirtualMemAlloc += e => Record(e, true);
        kernel.VirtualMemFree += e => Record(e, false);
        void Record(VirtualAllocTraceData e, bool alloc)
        {
            // PageFault_VirtualAlloc 的 ProcessId 位于 BaseAddress、RegionSize 之后。
            // TraceEvent 3.1.8 仅公开发起调用的 PID，跨进程调用时两者不同。
            var offset = 2 * e.PointerSize;
            if (e.EventDataLength < offset + 8) throw new InvalidDataException();
            if (Marshal.ReadInt32(e.DataStart, offset) == report.Pid)
                capture.Record(Time(e), e.ProcessID, e.ThreadID, alloc, (uint)e.Flags, e.BaseAddr, e.Length);
        }
        kernel.StackWalkStack += e =>
        {
            if (e.ProcessID != report.Pid || !capture.InRange(e.EventTimeStampQPC)) return;
            if (e.EventDataLength < 16 || (e.EventDataLength - 16) % e.PointerSize != 0)
                throw new InvalidDataException();
            var frames = new ulong[e.FrameCount];
            for (var i = 0; i < frames.Length; i++) frames[i] = e.InstructionPointer(i);
            capture.Stack(e.EventTimeStampQPC, e.ThreadID, frames);
        };
        if (!trace.Process()) throw new InvalidDataException();
        capture.Write(output, trace.EventsLost, observeLive);
    }

    // 与 Stopwatch 及 StackWalk 的原始事件时间精确匹配。
#pragma warning disable CS0618
    private static long Time(TraceEvent e) => e.TimeStampQPC;
#pragma warning restore CS0618

    internal sealed class Capture(int pid, long frequency, (string Name, long Time)[] points)
    {
        private const ulong KernelBase = 0x8000000000000000;
        private readonly record struct Key(long Time, int Thread);
        private readonly record struct Request(Key Key, bool Local, bool Alloc, uint Flags, ulong Address, long Size);
        private readonly List<Request> _events = [];
        private readonly List<(long Time, ulong Base, int Size, string Name)> _images = [];
        private readonly Dictionary<Key, ulong[]?> _stacks = [];
        private long _start = -1;
        private bool _covered;
        private int _lost, _buffersLost, _kernelStacks, _duplicateStacks;

        internal void Header(long time, int clock, long ticks, TimeSpan duration, int lost, int buffersLost)
        {
            if (lost < 0 || buffersLost < 0) throw new InvalidDataException();
            _lost = checked(_lost + lost);
            _buffersLost = checked(_buffersLost + buffersLost);
            if (clock != 1 || ticks != frequency) throw new InvalidDataException("WPR 与场景的 QPC 时钟不一致。");
            _covered |= time >= 0 && time <= points[0].Time &&
                (decimal)(points[^1].Time - time) * TimeSpan.TicksPerSecond <= (decimal)duration.Ticks * ticks;
        }

        internal void Start(long time, bool diagnostic)
        {
            if (time > points[^1].Time) return;
            if (time > points[0].Time || _start >= 0) throw new InvalidDataException("场景中途复用了 PID。");
            if (diagnostic) _start = time;
        }

        internal void Stop(long time)
        {
            if (time >= points[^1].Time || _start < 0) return;
            if (time >= points[0].Time) throw new InvalidDataException("目标进程提前退出。");
            // 同一 ETL 中更早的诊断轮次可能用过相同 PID。
            _start = -1;
            _events.Clear();
            _images.Clear();
            _stacks.Clear();
            _kernelStacks = _duplicateStacks = 0;
        }

        internal bool InRange(long time) => _start >= 0 && time >= _start && time <= points[^1].Time;

        internal void Record(long time, int caller, int thread, bool alloc, uint flags, ulong address, long size)
        {
            if (InRange(time)) _events.Add(new(new(time, thread), caller == pid, alloc, flags, address, size));
        }

        internal void Image(long time, ulong address, int size, string path)
        {
            if (InRange(time)) _images.Add((time, address, size, Path.GetFileName(path)));
        }

        internal void Stack(long time, int thread, ulong[] frames)
        {
            // x64 的内核栈和用户栈可拆为两条同键记录。只按目标进程的用户模块归因。
            if (frames.Length == 0 || frames[^1] >= KernelBase)
            {
                _kernelStacks++;
                return;
            }
            var key = new Key(time, thread);
            if (!_stacks.TryAdd(key, frames))
            {
                _stacks[key] = null;
                _duplicateStacks++;
            }
        }

        private static string Resolve(ulong[] frames, ulong[] bases, IList<(int Size, string Name)> modules)
        {
            // 与堆回放一致，合并连续同模块帧，遇到未知帧就截止。
            var chain = new List<string>(4);
            var previous = -1;
            foreach (var ip in frames)
            {
                if (ip >= KernelBase) continue;
                var index = Array.BinarySearch(bases, ip);
                if (index < 0) index = ~index - 1;
                if (index < 0 || ip - bases[index] >= (ulong)modules[index].Size ||
                    string.IsNullOrEmpty(modules[index].Name) || modules[index].Name.AsSpan().IndexOfAny('\t', '\r', '\n') >= 0)
                {
                    chain.Add("未知");
                    break;
                }
                if (index != previous) chain.Add($"{modules[index].Name}+0x{ip - bases[index]:X}");
                if (chain.Count == 4) break;
                previous = index;
            }
            return chain.Count == 0 ? "未知" : string.Join("←", chain);
        }

        internal void Write(TextWriter output, int eventsLost, Action<string, ulong, ulong, string>? observeLive = null)
        {
            var lost = Math.Max(eventsLost, _lost);
            var allocations = _events.Count(e => e.Alloc);
            output.WriteLine($"WPR\tPID={pid}\t进程启动QPC={_start}\t丢失事件={lost}\t丢失缓冲区={_buffersLost}" +
                $"\tVirtualAlloc={allocations}\tVirtualFree={_events.Count - allocations}");
            if (!_covered || _start < 0 || eventsLost != 0 || _lost != 0 || _buffersLost != 0 || allocations == 0)
                throw new InvalidDataException("WPR 未完整覆盖目标诊断进程或缺少 VirtualAlloc 事件。");

            var duplicates = _events.CountBy(e => e.Key).Where(g => g.Value > 1).Select(g => g.Key).ToHashSet();
            var images = _images.OrderBy(i => i.Time).ToArray();
            var modules = new SortedList<ulong, (int Size, string Name)>();
            ulong[] bases = [];
            int missingAlloc = 0, missingFree = 0, foreign = 0, unknown = 0, stacks = _stacks.Count + _duplicateStacks;
            IEnumerable<VirtualLifetime.Operation> Operations()
            {
                var next = 0;
                // 相同时间戳保留原始顺序，确保同址的释放和再分配按记录顺序执行。
                foreach (var e in _events.OrderBy(e => e.Key.Time))
                {
                    // 栈可能晚于模块卸载或同址重载，按触发事件的 QPC 还原当时的模块表。
                    var first = next;
                    while (next < images.Length && images[next].Time <= e.Key.Time)
                    {
                        var image = images[next++];
                        if (image.Size > 0) modules[image.Base] = (image.Size, image.Name);
                        else modules.Remove(image.Base);
                    }
                    if (first != next) bases = [.. modules.Keys];
                    var site = "未知";
                    if (!e.Local) foreign++;
                    else if (!_stacks.Remove(e.Key, out var frames))
                    {
                        if (e.Alloc) missingAlloc++;
                        else missingFree++;
                    }
                    else if (frames != null && !duplicates.Contains(e.Key))
                        site = Resolve(frames, bases, modules.Values);
                    if (site == "未知") unknown++;
                    yield return new(e.Key.Time, e.Alloc, e.Flags, e.Address, e.Size, site);
                }
            }
            VirtualLifetime.Replay(points, Operations(), output, observeLive);
            output.WriteLine($"WPR栈\t用户栈={stacks}\t纯内核栈={_kernelStacks}\t跨进程={foreign}" +
                $"\t缺分配栈={missingAlloc}\t缺释放栈={missingFree}\t孤栈={_stacks.Count}" +
                $"\t重复栈={_duplicateStacks}\t重复键={duplicates.Count}\t未知栈={unknown}");
        }
    }
}
