using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MemoryBaseline;

// 沿用便携包和配置隔离。WPF 渲染模式只作用于当前被测进程。
internal sealed class RenderCapture(string renderer, string scenario, string output)
{
    internal static void CheckArguments(string renderer, string scenario)
    {
        if (renderer is not ("default" or "software") || scenario is not ("C20" or "C50" or "E1080" or "E4K"))
            throw new ArgumentException();
    }

    internal bool Run(ProcessStartInfo start, string samples, string package)
    {
        CheckArguments(renderer, scenario);
        if (!output.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || File.Exists(output))
            throw new ArgumentException();
        var hash = BaselineSamples.Verify(samples);
        using var zip = File.OpenRead(package);
        var packageHash = Convert.ToHexString(SHA256.HashData(zip));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        start.ArgumentList.Add("--render-child");
        start.ArgumentList.Add(renderer);
        start.ArgumentList.Add(scenario);
        start.ArgumentList.Add(samples);
        start.Environment["Logging__Console__LogLevel__Default"] = "None";
        using var child = Process.Start(start)!;
        if (!child.WaitForExit(ProcessCapture.CaptureTimeout))
        {
            child.Kill();
            child.WaitForExit();
            throw new TimeoutException();
        }
        if (child.ExitCode != 0) return false;
        if (BaselineSamples.Verify(samples) != hash) throw new InvalidDataException();

        var path = Path.Combine(start.WorkingDirectory, "render.json");
        var result = RenderReport.ReadChild(path);
        if (result.Pid != child.Id || result.Renderer != renderer || result.Scenario != scenario)
            throw new InvalidDataException();
        var report = result with { SampleHash = hash, PackageHash = packageHash };
        report.Validate();
        using var file = new FileStream(output, FileMode.CreateNew);
        JsonSerializer.Serialize(file, report, new JsonSerializerOptions { WriteIndented = true });
        return true;
    }
}

internal sealed partial class ScenarioRun
{
    private RenderMetrics? _renderMetrics;
    private RenderMetrics Rendering => _renderMetrics ??= new(_process, scenario, renderer!);

    private sealed class RenderMetrics(Process process, string scene, string renderer)
    {
        private readonly List<RenderPoint> _points = [];
        private double _dpi;
        private int _tier;

        internal void Mark(string name, int liveWindows)
        {
            // 首个时点在 UI 线程。OCR 的结束回调可在另一线程，不能在该回调访问 WPF 窗口。
            if (name == "tray")
            {
                var expected = renderer == "software" ? RenderMode.SoftwareOnly : RenderMode.Default;
                if (RenderOptions.ProcessRenderMode != expected) throw new InvalidDataException();
                _tier = RenderCapability.Tier >> 16;
                _dpi = VisualTreeHelper.GetDpi(Application.Current.MainWindow).PixelsPerInchX;
            }
            var sample = MemorySample.Read(process.SafeHandle);
            var cpu = process.TotalProcessorTime.TotalMilliseconds;
            // 图片耗时包含 OCR 和回放，避免在图片操作中插入虚拟地址空间扫描。
            long? wc = scene is "C20" or "C50" ? ResidentPages.WriteCombineBytes(process) : null;
            _points.Add(new(name, sample.Timestamp, sample.WorkingSet, sample.PrivateWorkingSet,
                sample.PrivateBytes, wc, cpu, liveWindows));
        }

        internal void Save(InteractionStats? interaction)
        {
            var report = new RenderReport(renderer, scene, process.Id, "", "", Stopwatch.Frequency,
                _tier, _dpi, [.. _points], interaction);
            using var file = new FileStream("render.json", FileMode.CreateNew);
            JsonSerializer.Serialize(file, report);
        }
    }
}
