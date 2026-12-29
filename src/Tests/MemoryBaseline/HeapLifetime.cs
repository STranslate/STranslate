using Microsoft.Diagnostics.Runtime;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using System.IO;

namespace MemoryBaseline;

// xperf -heap 只报告采集期间观察到的堆请求。请求字节不能替代提交量或工作集。
internal static class HeapLifetime
{
    private const string Unknown = "未知";

    public static void Analyze(string reportPath, TextWriter output,
        Action<string, ulong, ulong, string>? observeLive = null)
    {
        var report = ScenarioReport.Read(reportPath);
        report.Validate();
        if (report.Mode is not ("trace" or "native")) throw new InvalidDataException();
        using var target = DataTarget.LoadDump(Path.ChangeExtension(reportPath, ".dmp"));
        if (target.DataReader.ProcessId != report.Pid) throw new InvalidDataException();
        var modules = target.EnumerateModules().OrderBy(m => m.ImageBase).ToArray();
        var bases = modules.Select(m => m.ImageBase).ToArray();
        var names = modules.Select(m => Path.GetFileName(m.FileName)).ToArray();
        var stacks = new Dictionary<string, string>();
        var frames = new List<string>(4);
        string Resolve(StackWalkStackTraceData stack)
        {
            // 每层保留进入该模块的首个偏移。遇到未知地址即止，不能跨过 JIT 帧猜上层。
            frames.Clear();
            var last = -1;
            for (var i = 0; i < stack.FrameCount && frames.Count < 4; i++)
            {
                var ip = stack.InstructionPointer(i);
                var index = Array.BinarySearch(bases, ip);
                if (index < 0) index = ~index - 1;
                if (index < 0 || modules[index].ImageSize <= 0 ||
                    ip - bases[index] >= (ulong)modules[index].ImageSize || string.IsNullOrEmpty(names[index]))
                {
                    frames.Add(Unknown);
                    break;
                }
                if (index != last) frames.Add($"{names[index]}+0x{ip - bases[index]:X}");
                last = index;
            }
            if (frames.Count == 0) return Unknown;
            var name = string.Join("←", frames);
            if (!stacks.TryGetValue(name, out var shared)) stacks[name] = shared = name;
            return shared;
        }

        var ledger = new Ledger(report.Points.Select(p => (p.Name, p.Timestamp)).ToArray());
        using var trace = new ETWTraceEventSource(Path.ChangeExtension(reportPath, ".etl"));
        var heap = new HeapTraceProviderTraceEventParser(trace);
        int alloc = 0, realloc = 0, free = 0, create = 0, destroy = 0, stacksRead = 0;
        var covered = false;
        trace.Kernel.EventTraceHeader += e =>
        {
            if (e.ReservedFlags != 1 || e.PerfFreq != report.ClockFrequency || e.EventsLost != 0 || e.BuffersLost != 0)
                throw new InvalidDataException("堆录制的 QPC 时钟不一致或存在丢失事件、缓冲区。");
            covered |= Time(e) >= 0 && Time(e) <= report.Points[0].Timestamp &&
                report.Points[^1].Timestamp - Time(e) <= trace.SessionDuration.TotalSeconds * e.PerfFreq;
        };
        heap.HeapTraceCreate += e =>
        {
            if (e.ProcessID == report.Pid) create++;
        };
        heap.HeapTraceAlloc += e =>
        {
            if (e.ProcessID != report.Pid) return;
            alloc++;
            ledger.Allocate(Time(e), e.ThreadID, e.HeapHandle, e.AllocAddress, e.AllocSize);
        };
        heap.HeapTraceReAlloc += e =>
        {
            if (e.ProcessID != report.Pid) return;
            realloc++;
            ledger.Allocate(Time(e), e.ThreadID, e.HeapHandle, e.NewAllocAddress, e.NewAllocSize, e.OldAllocAddress);
        };
        heap.HeapTraceFree += e =>
        {
            if (e.ProcessID != report.Pid) return;
            free++;
            ledger.Free(Time(e), e.ThreadID, e.HeapHandle, e.FreeAddress);
        };
        heap.HeapTraceDestroy += e =>
        {
            if (e.ProcessID != report.Pid) return;
            destroy++;
            ledger.Destroy(Time(e), e.HeapHandle);
        };
        trace.Kernel.StackWalkStack += e =>
        {
            if (e.ProcessID != report.Pid) return;
            stacksRead++;
            if (e.EventTimeStampQPC <= report.Points[^1].Timestamp)
                ledger.Stack(e.EventTimeStampQPC, e.ThreadID, Resolve(e));
        };
        if (!trace.Process() || !covered)
            throw new InvalidDataException("堆录制未完整覆盖本次场景。");
        ledger.Write(output, trace.EventsLost, observeLive);
        // 与 WPA 的整段原始事件数核对。此处包含 afterGc 后的记录，不受复合重分配去重影响。
        output.WriteLine($"全段\t分配={alloc}\t重分配={realloc}\t释放={free}\t创建={create}\t销毁={destroy}\t栈={stacksRead}");
    }

    // 与进程内 Stopwatch 和 StackWalk.EventTimeStampQPC 精确配对，不能换成四舍五入的相对毫秒。
#pragma warning disable CS0618
    private static long Time(TraceEvent e) => e.TimeStampQPC;
#pragma warning restore CS0618

    internal sealed class Ledger((string Name, long Time)[] points)
    {
        private sealed class Request : AllocationTimeline.Block
        {
            public int Allocations, Stacks;
        }

        // 事件按 QPC 排序，但栈可能迟于释放甚至同址复用。按原始时间和线程找到原分配。
        private readonly AllocationTimeline _timeline = new(points);
        private readonly Dictionary<(long Time, int Thread), Request> _requests = [];
        private readonly List<Request> _duplicates = [];
        private readonly Dictionary<(ulong Heap, ulong Address), Request> _live = [];
        private readonly Dictionary<int, (ulong Heap, ulong Address, Request? Previous)> _lastFree = [];
        private readonly Dictionary<int, Request> _lastAlloc = [];
        private int _alloc, _realloc, _free, _destroy, _compound, _failed;
        private int _unknownFree, _unknownOld, _reused, _stacks, _duplicateStacks;
        private long _replacedBytes;

        private Request Find(long time, int thread)
        {
            if (!_requests.TryGetValue((time, thread), out var block))
                _requests[(time, thread)] = block = new();
            return block;
        }

        public void Stack(long time, int thread, string site)
        {
            _stacks++;
            var block = Find(time, thread);
            if (++block.Stacks > 1)
            {
                _duplicateStacks++;
                site = Unknown;
            }
            if (block.Site != Unknown) block.Site = site;
        }

        public void Allocate(long time, int thread, ulong heap, ulong address, long size, ulong? old = null)
        {
            if (!_timeline.Advance(time)) return;
            if (size < 0) throw new InvalidDataException();
            if (old.HasValue) _realloc++;
            else _alloc++;
            var block = Find(time, thread);
            if (++block.Allocations > 1)
            {
                block.Site = Unknown;
                block = new() { Site = Unknown };
                _duplicates.Add(block);
            }
            // 迁址重分配在部分系统上连续发出 Alloc(新)、Free(旧)、ReAlloc(旧→新) 三条记录。
            // 核对线程、堆、前两次操作和实际存活对象后，仅计一次，旧址即使已被其他线程复用也不再删。
            var freed = _lastFree.Remove(thread, out var last);
            _lastAlloc.Remove(thread);
            if (address == 0)
            {
                _failed++;
                return;
            }
            var key = (heap, address);
            if (old is { } previous)
            {
                if (previous != address && freed && last.Heap == heap && last.Address == previous &&
                    last.Previous?.Size == size && _live.GetValueOrDefault(key) == last.Previous)
                {
                    _compound++;
                    return;
                }
                if (previous != 0 && !Release((heap, previous))) _unknownOld++;
            }
            if (_live.TryGetValue(key, out var stale))
            {
                _reused++;
                _replacedBytes += stale.Size;
                Release(key, replaced: true);
            }
            block.Address = address;
            block.Size = size;
            _live[key] = block;
            if (old == null) _lastAlloc[thread] = block;
            _timeline.Add(block);
        }

        public void Free(long time, int thread, ulong heap, ulong address)
        {
            if (!_timeline.Advance(time)) return;
            _free++;
            _lastAlloc.Remove(thread, out var previous);
            _lastFree[thread] = (heap, address, previous);
            if (!Release((heap, address))) _unknownFree++;
        }

        public void Destroy(long time, ulong heap)
        {
            if (!_timeline.Advance(time)) return;
            _destroy++;
            foreach (var key in _live.Keys.Where(k => k.Heap == heap).ToArray()) Release(key);
        }

        private bool Release((ulong Heap, ulong Address) key, bool replaced = false)
        {
            if (!_live.Remove(key, out var block)) return false;
            _timeline.Release(block, replaced);
            return true;
        }

        public void Write(TextWriter output, int lost, Action<string, ulong, ulong, string>? observeLive = null,
            int buffersLost = 0)
        {
            // 缺少释放事件会高估存活量，不能继续计算峰值和驻留页归因。
            if (_alloc + _realloc == 0 || lost != 0 || buffersLost != 0)
                throw new InvalidDataException("堆事件为空或存在丢失事件、缓冲区。");
            int missing = 0, extra = 0;
            foreach (var request in _requests.Values)
            {
                if (request.Allocations == 0) extra += request.Stacks;
                else missing += Math.Max(0, request.Allocations - request.Stacks);
            }

            var summary = $"分配={_alloc}\t重分配={_realloc}\t释放={_free}\t销毁={_destroy}\t复合重分配={_compound}" +
                $"\t空地址={_failed}\t未知释放={_unknownFree}\t未知旧址={_unknownOld}\t同址覆盖={_reused}\t覆盖字节={_replacedBytes}" +
                $"\t栈={_stacks}\t缺栈={missing}\t孤栈={extra}\t重复栈={_duplicateStacks}\t重复键={_duplicates.Count}" +
                $"\t丢失事件={lost}\t丢失缓冲区={buffersLost}";
            _timeline.Write(output, summary, _requests.Values.Concat(_duplicates), observeLive);
        }
    }
}

// 两种追踪共用检查点和排序。以事件序号区分同一 QPC 下的操作，峰值栈对应同一个全局峰值时刻。
internal sealed class AllocationTimeline
{
    internal class Block
    {
        public string? Site;
        public ulong Address;
        public long Size;
        public int Start, End = int.MaxValue, ReleasedAt = -1;
        public bool LiveAt(int step) => Start <= step && step < End;
    }

    private sealed class Point(string name, long time)
    {
        public readonly string Name = name;
        public readonly long Time = time;
        public int Step;
        public long Live, Added, Freed, Peak, Replaced;
    }

    private sealed class Group(int count)
    {
        public long Peak, End, Idle, Total;
        public readonly long[] Freed = new long[count];
    }

    private readonly Point[] _points;
    private int _index, _step, _peakStep;
    private long _liveBytes, _peakBytes, _previousTime, _peakTime;

    public AllocationTimeline((string Name, long Time)[] points)
    {
        if (points.Length < 2 || points[0].Time < 0 || points[^1].Time == long.MaxValue ||
            points[^1].Name != "afterGc" || !points.Any(p => p.Name == "idle60") ||
            points.Any(p => string.IsNullOrEmpty(p.Name) || !p.Name.All(char.IsAsciiLetterOrDigit)) ||
            points.Select(p => p.Name).Distinct().Count() != points.Length ||
            points.Zip(points.Skip(1)).Any(p => p.First.Time > p.Second.Time))
            throw new InvalidDataException();
        _points = points.Select(p => new Point(p.Name, p.Time)).ToArray();
    }

    public bool Advance(long time)
    {
        if (time < _previousTime) throw new InvalidDataException();
        _previousTime = time;
        while (_index < _points.Length && time > _points[_index].Time)
        {
            var point = _points[_index++];
            point.Live = _liveBytes;
            point.Step = _step;
            if (_index < _points.Length) _points[_index].Peak = _liveBytes;
        }
        if (_index == _points.Length) return false;
        _step++;
        return true;
    }

    public void Add(Block block)
    {
        block.Start = _step;
        _liveBytes = checked(_liveBytes + block.Size);
        var point = _points[_index];
        point.Added = checked(point.Added + block.Size);
        point.Peak = Math.Max(point.Peak, _liveBytes);
        if (_liveBytes > _peakBytes)
        {
            _peakBytes = _liveBytes;
            _peakStep = _step;
            _peakTime = _previousTime;
        }
    }

    public void Release(Block block, bool replaced)
    {
        block.End = _step;
        _liveBytes -= block.Size;
        if (replaced) _points[_index].Replaced += block.Size;
        else
        {
            block.ReleasedAt = _index;
            _points[_index].Freed += block.Size;
        }
    }

    public void Write(TextWriter output, string summary, IEnumerable<Block> blocks,
        Action<string, ulong, ulong, string>? observeLive = null, string prefix = "")
    {
        Advance(long.MaxValue);
        var groups = new Dictionary<string, Group>();
        var idle = _points.Single(p => p.Name == "idle60");
        var end = _points[^1];
        var unknown = new long[_points.Length];
        var partial = new long[_points.Length];
        long partialPeak = 0;
        foreach (var block in blocks)
        {
            // 未形成分配的事件没有起点。合法的零字节堆请求仍可在回调中按地址辨认。
            if (block.Start == 0) continue;
            var site = block.Site ?? "未知";
            if (!groups.TryGetValue(site, out var group)) groups[site] = group = new(_points.Length);
            group.Total += block.Size;
            if (block.LiveAt(_peakStep)) group.Peak += block.Size;
            if (block.ReleasedAt >= 0) group.Freed[block.ReleasedAt] += block.Size;
            if (site == "未知" || site.EndsWith("←未知", StringComparison.Ordinal))
            {
                var bytes = site == "未知" ? unknown : partial;
                if (site != "未知" && block.LiveAt(_peakStep)) partialPeak += block.Size;
                for (var i = 0; i < _points.Length; i++)
                    if (block.LiveAt(_points[i].Step)) bytes[i] += block.Size;
            }
            if (block.LiveAt(idle.Step))
            {
                group.Idle += block.Size;
                observeLive?.Invoke(idle.Name, block.Address, (ulong)block.Size, site);
            }
            if (block.LiveAt(end.Step))
            {
                group.End += block.Size;
                observeLive?.Invoke(end.Name, block.Address, (ulong)block.Size, site);
            }
        }

        output.WriteLine($"{prefix}概况\t{summary}\t峰值字节={_peakBytes}\t峰值QPC={_peakTime}" +
            $"\t峰值未知字节={groups.GetValueOrDefault("未知")?.Peak ?? 0}\t峰值部分解析字节={partialPeak}");
        output.WriteLine($"{prefix}检查点列\t名称\t存活B\t区间分配B\t区间释放B\t未知存活B\t区间峰值B\t区间覆盖B\t部分解析存活B");
        for (var i = 0; i < _points.Length; i++)
        {
            var p = _points[i];
            output.WriteLine($"{prefix}检查点\t{p.Name}\t{p.Live}\t{p.Added}\t{p.Freed}\t{unknown[i]}\t{p.Peak}\t{p.Replaced}\t{partial[i]}");
        }
        output.WriteLine($"{prefix}栈列\t模块与偏移\t全局峰值时B\t末端B\t累计分配B\t各区间释放B\t空闲B");
        Top("峰值栈", g => g.Peak);
        Top("空闲栈", g => g.Idle);
        Top("末端栈", g => g.End);

        void Top(string label, Func<Group, long> select)
        {
            foreach (var (name, g) in groups.Where(p => select(p.Value) > 0)
                .OrderByDescending(p => select(p.Value)).ThenBy(p => p.Key, StringComparer.Ordinal).Take(12))
                output.WriteLine($"{prefix}{label}\t{name}\t{g.Peak}\t{g.End}\t{g.Total}\t{string.Join(',', g.Freed)}\t{g.Idle}");
        }
    }
}
