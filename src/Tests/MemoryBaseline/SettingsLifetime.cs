using Microsoft.Extensions.DependencyInjection;
using STranslate.Views;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace MemoryBaseline;

// 按对象身份计数，避免把同一页的多次选中或插件跨窗口复用的控件重复计入。
internal sealed record SettingsSnapshot(int Rounds, int Selections, int Walks, int VisitedPeers,
    int Pages, int Controls, int LivePages, int LiveScopes, int LiveControls)
{
    internal void Validate(string scenario, int round)
    {
        var services = SettingsLifetime.Services(scenario).Length;
        var walks = SettingsLifetime.WalksPeers(scenario) ? round * services : 0;
        if (Rounds != round || Selections != round * services || Walks != walks ||
            (walks == 0 ? VisitedPeers != 0 : VisitedPeers < 2 * walks) ||
            Pages != round * (services == 1 ? 1 : 2) || Controls < services || Controls > Selections ||
            LivePages < 0 || LivePages > Pages || LiveScopes < 0 || LiveScopes > Rounds ||
            LiveControls < 0 || LiveControls > Controls)
            throw new InvalidDataException();
    }
}

internal sealed class SettingsLifetime(string scenario)
{
    internal const int Rounds = 20;
    private static readonly FieldInfo ScopeField =
        typeof(SettingsWindow).GetField("_serviceScope", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly List<WeakReference> _pages = [];
    private readonly List<WeakReference> _scopes = [];
    private readonly List<WeakReference> _controls = [];
    private int _selections;
    private int _walks;
    private int _visitedPeers;

    internal static bool IsLegacy(string name) => name is "CLegacy" or "CLegacyPeers";
    internal static bool IsSettings(string name) => name is "COcr" or "COcrPeers" or "C" or "CPeers" || IsLegacy(name);
    internal static bool WalksPeers(string name) => name is "COcrPeers" or "CPeers" or "CLegacyPeers";

    internal static string[] Services(string name) => name switch
    {
        "COcr" or "COcrPeers" => ["Ocr.OpenAI"],
        "CLegacy" or "CLegacyPeers" => ["Translate.GoogleWebsite"],
        "C" or "CPeers" => ["Ocr.OpenAI", "Ocr.Baidu", "Translate.OpenAI", "Translate.BigModel", "Translate.DeepL"],
        _ => throw new ArgumentException(nameof(name))
    };

    internal void Visit(Window window, FrameworkElement page, Control control)
    {
        if (!page.IsLoaded || !control.IsLoaded || Window.GetWindow(page) != window || Window.GetWindow(control) != window)
            throw new InvalidDataException();
        Track(_pages, page);
        Track(_controls, control);
        _selections++;
        if (WalksPeers(scenario))
        {
            _visitedPeers += WalkAutomationTree(window, control);
            _walks++;
        }
    }

    private static void Track(List<WeakReference> references, object target)
    {
        if (!references.Any(r => ReferenceEquals(r.Target, target)))
            references.Add(new WeakReference(target));
    }

    // 从真实窗口节点进入，确认遍历到当前插件的设置控件。局部集合不能跨导航持有节点。
    internal static int WalkAutomationTree(Window window, Control control)
    {
        var root = UIElementAutomationPeer.CreatePeerForElement(window) ?? throw new InvalidDataException();
        var visited = new HashSet<AutomationPeer>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<AutomationPeer>();
        pending.Push(root);
        while (pending.TryPop(out var peer))
        {
            if (!visited.Add(peer)) continue;
            // 同一页面切换插件后，GetChildren 可能仍返回上一个控件。只刷新自动化子节点缓存。
            peer.ResetChildrenCache();
            if (peer.GetChildren() is { } children)
                foreach (var child in children) pending.Push(child);
        }

        if (UIElementAutomationPeer.FromElement(control) is not { } selected || !visited.Contains(selected))
            throw new InvalidDataException();
        return visited.Count;
    }

    internal void Closed(SettingsWindow window) =>
        Closed(window, ScopeField.GetValue(window) as IServiceScope ?? throw new InvalidDataException());

    internal void Closed(Window window, IServiceScope scope)
    {
        if (window.IsVisible || window.Content != null || window.DataContext != null)
            throw new InvalidDataException();

        // Dispose 与可回收是两件事。已释放的 scope 若仍由窗口持有，弱引用也会存活。
        try
        {
            scope.ServiceProvider.GetService(typeof(IServiceProvider));
            throw new InvalidDataException();
        }
        catch (ObjectDisposedException)
        {
            _scopes.Add(new WeakReference(scope));
        }
    }

    internal SettingsSnapshot? Snapshot() => _scopes.Count == 0 ? null : new(
        _scopes.Count, _selections, _walks, _visitedPeers, _pages.Count, _controls.Count,
        _pages.Count(r => r.IsAlive), _scopes.Count(r => r.IsAlive), _controls.Count(r => r.IsAlive));

    // 单独验收全部四组，保留未通过时的诊断报告，不能用中位数掩盖单轮残留。
    internal static bool Verify(ScenarioReport[] reports, TextWriter output)
    {
        if (reports.Any(r => r.Mode != "diagnostic" || !IsSettings(r.Scenario) || IsLegacy(r.Scenario) || r.Points.Length == 0) ||
            reports.Select(r => (r.Pid, r.Points[0].Timestamp)).Distinct().Count() != reports.Length ||
            reports.Select(r => (r.PackageHash, r.SampleHash)).Distinct().Count() != 1)
            throw new InvalidDataException();

        var passed = true;
        foreach (var name in new[] { "COcr", "COcrPeers", "C", "CPeers" })
        {
            var group = reports.Where(r => r.Scenario == name).ToArray();
            ScenarioReport.Summarize(group);
            foreach (var report in group)
            {
                var last = report.Points[^1];
                var counts = last.Settings ?? throw new InvalidDataException();
                output.WriteLine($"{name} / PID {report.Pid} / 回收后存活窗口 {last.LiveWindows}/{counts.Rounds}，页面 {counts.LivePages}/{counts.Pages}，" +
                    $"作用域 {counts.LiveScopes}/{counts.Rounds}，设置控件 {counts.LiveControls}/{counts.Controls}");
                passed &= last.LiveWindows == 0 && counts is { LiveScopes: 0, LivePages: 0, LiveControls: 0 };
            }
        }
        return passed;
    }
}
