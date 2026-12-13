using Microsoft.Diagnostics.Runtime;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using System.IO;

namespace MemoryBaseline;

// 仅在采集结束后读取同名的本机转储和 ETL，不访问运行中的应用，也不输出对象字段值。
internal static class TraceAnalysis
{
    public static bool Analyze(string path)
    {
        var report = ScenarioReport.Read(path);
        report.Validate();
        if (report.Mode != "trace") throw new InvalidDataException();

        using var target = DataTarget.LoadDump(Path.ChangeExtension(path, ".dmp"));
        if (target.DataReader.ProcessId != report.Pid) throw new InvalidDataException();
        using var runtime = target.ClrVersions.Single().CreateRuntime();
        var found = PrintWindowRoots(runtime.Heap, report.Scenario);
        var traced = PrintNativeStacks(target, Path.ChangeExtension(path, ".etl"), report.Pid);
        return traced && found == (report.Points[^1].LiveWindows ?? 0);
    }

    private static int PrintWindowRoots(ClrHeap heap, string scenario)
    {
        if (scenario is "A" or "B" or "BOnline") return 0;
        var windows = heap.EnumerateObjects().Where(o => o.Type?.Name is "STranslate.Views.SettingsWindow"
            or "STranslate.Views.ImageTranslateCompactWindow" or "STranslate.Views.PinnedImageTranslateWindow")
            .Select(o => o.Address).ToHashSet();
        var total = windows.Count;
        Console.WriteLine($"回收后仍在堆上的已关闭窗口 {total}");
        if (total == 0) return 0;

        // 从全部强根广度优先查找，每个窗口只输出一条最短路径。
        var pending = new Queue<ClrObject>();
        var parents = new Dictionary<ulong, ulong>();
        var roots = new Dictionary<ulong, string>();
        foreach (var root in heap.EnumerateRoots())
        {
            if (!root.Object.IsValid || !parents.TryAdd(root.Object.Address, 0)) continue;
            roots[root.Object.Address] = root.RootKind.ToString();
            pending.Enqueue(root.Object);
        }

        while (windows.Count != 0 && pending.TryDequeue(out var current))
        {
            if (windows.Remove(current.Address))
            {
                var path = new Stack<string>();
                for (var address = current.Address; address != 0; address = parents[address])
                {
                    path.Push(heap.GetObject(address).Type?.Name ?? "?");
                    if (roots.TryGetValue(address, out var kind)) path.Push(kind);
                }
                Console.WriteLine(string.Join(" → ", path));
            }
            foreach (var child in current.EnumerateReferences(carefully: true, considerDependantHandles: true))
                if (child.IsValid && parents.TryAdd(child.Address, current.Address))
                    pending.Enqueue(child);
        }
        if (windows.Count != 0) throw new InvalidDataException();
        return total;
    }

    private static bool PrintNativeStacks(DataTarget target, string path, int pid)
    {
        // 仅按转储中的模块范围解析，遇到无映射地址（如 JIT 代码）就停止，避免猜测符号。
        var modules = target.EnumerateModules().OrderBy(m => m.ImageBase).ToArray();
        var bases = modules.Select(m => m.ImageBase).ToArray();
        var names = modules.Select(m => Path.GetFileName(m.FileName)).ToArray();
        var groups = new Dictionary<string, int>();
        var frames = new List<string>(4);
        int stacks = 0, resolved = 0;
        using var trace = new ETWTraceEventSource(path);
        trace.Kernel.StackWalkStack += stack =>
        {
            if (stack.ProcessID != pid) return;
            stacks++;
            frames.Clear();
            for (var i = 0; i < stack.FrameCount && frames.Count < 4; i++)
            {
                var ip = stack.InstructionPointer(i);
                var index = Array.BinarySearch(bases, ip);
                if (index < 0) index = ~index - 1;
                if (index < 0 || ip - bases[index] >= (ulong)modules[index].ImageSize) break;
                var name = names[index];
                if (!string.IsNullOrEmpty(name) && (frames.Count == 0 || frames[^1] != name)) frames.Add(name);
            }
            if (frames.Count == 0) return;
            resolved++;
            var key = string.Join(" ← ", frames);
            groups[key] = groups.GetValueOrDefault(key) + 1;
        };
        trace.Process();
        Console.WriteLine($"堆分配栈 {stacks}，可定位模块 {resolved}，丢失事件 {trace.EventsLost}");
        foreach (var pair in groups.OrderByDescending(p => p.Value).Take(10))
            Console.WriteLine($"{pair.Value} | {pair.Key}");
        return resolved > 0 && trace.EventsLost == 0;
    }
}
