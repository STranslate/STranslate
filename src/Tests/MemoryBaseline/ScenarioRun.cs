using CommunityToolkit.Mvvm.DependencyInjection;
using iNKORE.UI.WPF.Modern;
using STranslate;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.ViewModels;
using STranslate.ViewModels.Pages;
using STranslate.Views;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun(string mode, string scenario, string samples, string? warmup = null, string? renderer = null)
{
    // 不进入单实例、通知安装、全局热键、后台更新和远程备份流程。
    private sealed class IsolatedApp : App
    {
        protected override void OnStartup(StartupEventArgs e) { }
    }

    private readonly List<Checkpoint> _points = [];
    private bool CollectPages => mode is "native" or "va";
    private readonly List<WeakReference> _closed = [];
    private readonly SettingsLifetime? _settingsLifetime = mode != "natural" && SettingsLifetime.IsSettings(scenario)
        ? new SettingsLifetime(scenario) : null;
    private readonly Process _process = Process.GetCurrentProcess();

    private static T Get<T>() where T : class => Ioc.Default.GetRequiredService<T>();

    public static bool Execute(string mode, string scenario, string samples, string? warmup = null, string? renderer = null)
    {
        Program.CheckIsolation(mode == "layout" && scenario == "roaming");
        var run = new ScenarioRun(mode, scenario, samples, warmup, renderer);
        try
        {
            Prepare(scenario, samples);
            run.Mark("start");
            var app = new IsolatedApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            run.Mark("beforeResources");
            // WPF 不允许将发布包的 App.baml 加载到其他程序集中的子类，按 App.xaml 的原顺序加载字典。
            var resources = app.Resources.MergedDictionaries;
            var theme = new ThemeResources();
            theme.BeginInit();
            theme.EndInit();
            resources.Add(theme);
            resources.Add(new iNKORE.UI.WPF.Modern.Controls.XamlControlsResources());
            foreach (var uri in new[]
            {
                "STranslate.Plugin;component/ModelSelection/ModelPickerResources.xaml",
                "XamlFlair.WPF;component/DefaultAnimations.xaml",
                "STranslate;component/Resources/CustomStyles.xaml",
                "STranslate;component/Themes/Generic.xaml"
            })
                resources.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/" + uri) });
            resources.Add(new ResourceDictionary { Source = new Uri(Path.Combine(AppContext.BaseDirectory, "Languages", "en.xaml")) });
            run.Mark("resources");

            var frame = new DispatcherFrame();
            var task = app.Dispatcher.InvokeAsync(async () =>
            {
                try { await run.RunAsync(app); }
                finally { frame.Continue = false; }
            }).Task.Unwrap();
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
            if (mode is not ("layout" or "render"))
            {
                File.WriteAllText("points.tmp", JsonSerializer.Serialize(run._points));
                File.Move("points.tmp", "points.json");
            }
            var finished = mode is not ("trace" or "native") || Console.ReadLine() == "done";
            ((MainWindow)app.MainWindow).Dispose();
            return finished;
        }
        finally
        {
            run._process.Dispose();
        }
    }

    private static void Prepare(string scenario, string samples)
    {
        // App 构造函数会同步启动项和计划任务。临时副本禁用自启，发现现有任务或匹配的快捷方式时拒绝启动。
        var uac = typeof(App).Assembly.GetType("STranslate.Helpers.UACHelper", throwOnError: true)!;
        if ((bool)uac.GetMethod("Exist")!.Invoke(null, null)! || Utilities.IsStartup())
            throw new InvalidOperationException();
        var file = Path.Combine(DataLocation.SettingsDirectory, "Settings.json");
        var settings = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (settings["StartMode"]?.GetValue<string>() != "normal" ||
            settings["HideOnStartup"]?.GetValue<bool>() != true || settings["AutoStartup"] == null)
            throw new InvalidDataException();
        settings["AutoStartup"] = false;
        settings["EnableExternalCall"] = false;
        settings["IsMouseSelectionTranslationEnabled"] = false;
        settings["IsMouseSelectionIconEnabled"] = false;
        settings["CopyAfterOcr"] = false;
        File.WriteAllText(file, settings.ToJsonString());
        Directory.CreateDirectory(DataLocation.CacheDirectory);
        if (scenario is "D" or "history-pages")
            File.Copy(Path.Combine(samples, BaselineSamples.Database), Path.Combine(DataLocation.CacheDirectory, "history.db"));
    }

    private void Mark(string name)
    {
        if (mode == "layout")
        {
            if (scenario is "pages" or "pages-scan")
                CheckAssemblies(name, scenario == "pages-scan" && name != "start");
            return;
        }
        if (mode == "render")
        {
            if (name is "tray" or "imageReady" or "ocr" or "imageTranslated" or "retryOcr" or "retried" or "pinOnly")
                MarkRender(name);
            return;
        }
        int? live = _closed.Count == 0 ? null : _closed.Count(w => w.IsAlive);
        if (mode == "natural")
        {
            var memory = MemorySample.Read(_process.SafeHandle);
            _points.Add(new(name, memory.Timestamp, memory, null, null, live));
        }
        else
        {
            _points.Add(new(name, Stopwatch.GetTimestamp(), null, GC.GetGCMemoryInfo().TotalCommittedBytes,
                GC.GetTotalAllocatedBytes(precise: true), live, _settingsLifetime?.Snapshot()));
            if (CollectPages && NeedsPageScan(name))
            {
                // 由父进程查询，不把扫描缓冲区计入被测进程。完成后再进入下一个操作。
                File.WriteAllText("scan.tmp", name);
                File.Move("scan.tmp", "scan.ready");
                if (Console.ReadLine() != "continue") throw new InvalidOperationException();
            }
        }
    }

    internal static bool NeedsPageScan(string name) => name is
        "start" or "resources" or "services" or "mainCreated" or "tray" or "firstFrame" or "translated" or
        "hidden" or "settingsCreated" or "settingsFrame" or "settings1" or "settings5" or "settings10" or
        "settings20" or "captureSample" or "imageReady" or "imageTranslated" or "pinOnly" or "closed" or
        "idle60" or "afterGc";

    private async Task RunAsync(IsolatedApp app)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var settings = Get<Settings>();
        var plugins = Get<PluginManager>();
        var check = scenario is "plugins-eager" or "plugins-deferred" ? new PluginLoadCheck(_process) : null;
        var measureIdle = ScenarioReport.IsIdleScenario(scenario);
        if (!Program.LoadAndCheck(settings, Get<ServiceSettings>(), plugins, Get<ServiceManager>(), check, measureIdle))
            throw new InvalidDataException();
        Mark("services");
        if (mode == "layout" && scenario is "services-eager" or "services-lazy" or "services-upgraded")
            CheckServiceCount(scenario, "services");
        Get<SqlService>().InitializeDB();
        _ = Get<PinnedWindowController>();
        if (scenario is "B" or "IdleB")
            OfflineServices.PrepareTranslation(Get<TranslateService>(), settings, samples);
        if (scenario == "service-views")
            OfflineServices.UseLocalPlugins(Get<TranslateService>().Services.Where(s => s.IsEnabled));
        if (scenario is "BOnline" or "service-views")
        {
            settings.AutoTranslate = false;
            settings.CopyAfterTranslation = CopyAfterTranslation.NoAction;
            settings.CopyAfterTranslationNotAutomatic = false;
            settings.TextPreprocessing = new();
            settings.SourceLang = LangEnum.English;
            settings.TargetLang = LangEnum.ChineseSimplified;
        }
        if (scenario is "E1080" or "E4K" or "Idle4K")
            OfflineServices.PrepareImageTranslation(Get<TranslateService>(), Get<OcrService>(), settings, Mark);
        var main = new MainWindow { Title = Constant.AppName };
        app.MainWindow = main;
        new WindowInteropHelper(main).EnsureHandle();
        if (CollectPages) Mark("mainCreated");
        settings.LazyInitialize();
        if (warmup == null) PrepareHiddenLayout(main);
        else MeasureWarmup(main, warmup);
        await Idle();
        if (main.IsVisible || main.FindName("PART_NotifyIcon") is not FrameworkElement { Visibility: Visibility.Visible })
            throw new InvalidOperationException();
        Mark("tray");
        if (measureIdle)
        {
            await MeasureIdleAsync(app, main);
            return;
        }
        if (mode == "render")
        {
            await RunRenderAsync();
            return;
        }
        if (mode == "layout")
        {
            if (check != null) await check.VerifyAsync(plugins, settings, samples, scenario == "plugins-deferred");
            else if (scenario == "settings-ui") await VerifySettingsUiAsync();
            else if (scenario == "history-pages") await VerifyHistoryPagesAsync(samples);
            else if (scenario == "image-display") await VerifyImageDisplayAsync(settings);
            else if (scenario == "languages") VerifyLanguageResources();
            else if (scenario is "services-eager" or "services-lazy" or "services-upgraded")
                VerifyServices(scenario);
            else if (scenario is "pages" or "pages-scan") await VerifyPagesAsync(scenario == "pages-scan");
            else if (scenario == "row-animations") await VerifyRowAnimationsAsync(main);
            else if (scenario == "service-views") await VerifyServiceViewsAsync(main);
            else if (scenario == "header-actions") await VerifyHeaderActionsAsync(main, settings);
            else if (scenario == "icons") VerifyIcons(main);
            else if (scenario == "warmup") await VerifyWarmupAsync(main, settings, warmup);
            else if (RowCase.All.FirstOrDefault(c => c.Name == scenario) is { } test)
                await VerifyRowsAsync(main, test);
            else await VerifyLayoutAsync(main, settings);
            return;
        }
        switch (scenario)
        {
            case "A": break;
            case "B":
            case "BOnline":
                await TranslateAsync(main);
                break;
            case var name when SettingsLifetime.IsSettings(name):
                for (var round = 1; round <= SettingsLifetime.Rounds; round++)
                {
                    await SettingsAsync(scenario);
                    await Idle();
                    Mark($"settings{round}");
                }
                break;
            case "D":
                await HistoryAsync();
                await Idle();
                Mark("closed");
                break;
            case "E1080":
            case "E4K":
                await ImageAsync();
                await Idle();
                Mark("closed");
                break;
            default: throw new ArgumentException();
        }
        await WaitIdleMinuteAsync(_points[^1].Timestamp);
        Mark("idle60");
        if (scenario is "B" or "BOnline")
        {
            await ShowMainAsync(main);
            Mark("secondFrame");
        }
        if (mode != "natural")
        {
            CollectForDiagnostics();
            Mark("afterGc");
        }
    }

    private async Task MeasureIdleAsync(App app, MainWindow main)
    {
        // 隔离进程跳过了 OnStartup。用同一探针测量尚无回收服务的旧包和启用服务的新包。
        var startService = typeof(App).GetMethod("StartIdleMemoryReclamation", BindingFlags.NonPublic | BindingFlags.Instance);
        startService?.Invoke(app, null);
        if (scenario == "IdleB")
            await TranslateAsync(main);
        else
        {
            await ShowMainAsync(main);
            Mark("firstFrame");
            Get<MainWindowViewModel>().Hide();
            if (scenario == "IdleC")
            {
                for (var i = 0; i < SettingsLifetime.Rounds; i++)
                    await SettingsAsync("C");
            }
            else await ImageAsync();
            await Idle();
            Mark("closed");
        }

        var start = _points[^1].Timestamp;
        var gen2 = GC.CollectionCount(2);
        var lastBlockingGc = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
        foreach (var seconds in new[] { 55, 60, 70 })
        {
            await WaitIdleAsync(start, TimeSpan.FromSeconds(seconds));
            if (app.Windows.Cast<Window>().Any(w => w.IsVisible)) throw new InvalidDataException();
            Mark($"idle{seconds}");
        }
        await ShowMainAsync(main);
        Mark("secondFrame");
        if (!main.IsVisible || (scenario == "IdleB" && Get<MainWindowViewModel>().InputText != BaselineSamples.Input))
            throw new InvalidDataException();
        var gc = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        var pause = gc.Index == lastBlockingGc ? TimeSpan.Zero : gc.PauseDurations[0] + gc.PauseDurations[1];
        Console.WriteLine($"空闲服务已接入 {startService != null}，最近一次完整阻塞 GC 暂停 {pause.TotalMilliseconds:F2} ms，等待至唤起期间二代回收次数 {GC.CollectionCount(2) - gen2}");
    }

    private static Task WaitIdleMinuteAsync(long start) => WaitIdleAsync(start, TimeSpan.FromSeconds(60));

    private static async Task WaitIdleAsync(long start, TimeSpan idle)
    {
        // Windows 计时器可能略早唤醒，按采样使用的同一时钟确认已到采样时点。
        var delay = idle - Stopwatch.GetElapsedTime(start);
        if (delay > TimeSpan.Zero) await Task.Delay(delay);
        while (Stopwatch.GetElapsedTime(start) < idle)
            await Task.Delay(1);
        await Idle();
    }

    private static void CollectForDiagnostics()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    private static void PrepareHiddenLayout(MainWindow main) =>
        typeof(MainWindow).GetMethod("PrepareHiddenLayout", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, null);

    private Task ShowMainAsync(MainWindow main) =>
        scenario == "BOnline" ? TestDesktop.ToggleAsync(main, Get<HotkeySettings>().OpenWindowHotkey.Key) : ShowAsync(main);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    private static async Task ShowAsync(Window window, bool waitForFrame = false)
    {
        // 保留 HWND 和 WPF 布局流程，但不在用户桌面上弹窗或抢焦点。
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, 13, 1, sizeof(int))); // DWMWA_CLOAK
        if (window is not MainWindow && !waitForFrame)
        {
            window.Show();
            await Idle();
            return;
        }
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRendered(object? sender, EventArgs args) => rendered.TrySetResult();
        CompositionTarget.Rendering += OnRendered;
        try
        {
            window.Show();
            window.InvalidateVisual();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            CompositionTarget.Rendering -= OnRendered;
        }
    }

    private async Task TranslateAsync(MainWindow main)
    {
        var vm = Get<MainWindowViewModel>();
        // 联网验收只临时调用免密钥的内置翻译，保留原有七个启用服务，不触发用户的付费服务。
        var live = scenario == "BOnline" ? vm.TranslateService.Services.First(s => s.MetaData is
            { IsPrePlugin: true, AssemblyName: "STranslate.Plugin.Translate.ICibaTranslateBuiltIn" }) : null;
        TranslateResult[] results = live != null ? [((ITranslatePlugin)live.Plugin).TransResult] :
            vm.TranslateService.Services.Where(s => s.IsEnabled)
                .Select(s => s.Plugin).OfType<ITranslatePlugin>().Select(p => p.TransResult).ToArray();
        var first = 0;
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(TranslateResult.Text) && sender is TranslateResult { Text.Length: > 0 } &&
                Interlocked.Exchange(ref first, 1) == 0)
                Mark("firstText");
        }
        foreach (var result in results) result.PropertyChanged += OnChanged;
        var input = File.ReadAllText(Path.Combine(samples, BaselineSamples.Source));
        if (input != BaselineSamples.Input) throw new InvalidDataException();
        Mark("show");
        await ShowMainAsync(main);
        Mark("firstFrame");
        vm.InputText = input;
        if (live == null)
            await vm.TranslateCommand.ExecuteAsync(null);
        else
        {
            live.Options!.TemporaryDisplay = true;
            await vm.SingleTranslateCommand.ExecuteAsync(live);
        }
        await Idle();
        Mark("translated");
        foreach (var result in results) result.PropertyChanged -= OnChanged;
        if (first == 0 || results.Any(t => !t.IsSuccess || t.Text.Length == 0) ||
            (live == null ? !results.Any(t => t.Text == BaselineSamples.Reply) :
                !results[0].Text.Any(c => c is >= '\u4e00' and <= '\u9fff')))
            throw new InvalidDataException();
        vm.Hide();
        await Idle();
        Mark("hidden");
    }

    private async Task ImageAsync()
    {
        // 借用截图期间的贴图隐藏机制，避免创建贴图时激活窗口。没有执行截图。
        var begin = typeof(PinnedWindowController).GetMethod("BeginCaptureAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await using var lease = await (ValueTask<IAsyncDisposable?>)begin.Invoke(Get<PinnedWindowController>(), [CancellationToken.None])!;
        if (lease == null) throw new InvalidOperationException();
        await CreatePinAsync();
        await Idle();
        Mark("pinOnly");
        var pin = Application.Current.Windows.OfType<PinnedImageTranslateWindow>().Single();
        pin.Close();
        _closed.Add(new WeakReference(pin));
    }

    private async Task CreatePinAsync()
    {
        var file = scenario == "E1080" ? BaselineSamples.FullHd : BaselineSamples.UltraHd;
        using var image = new System.Drawing.Bitmap(Path.Combine(samples, file));
        if (CollectPages) Mark("captureSample");
        var source = new ImageTranslateCompactWindow();
        source.PlaceForCapture(null, image.Size);
        await ShowAsync(source, waitForFrame: CollectPages);
        var vm = (ImageTranslateWindowViewModel)source.DataContext;
        Mark("imageReady");
        await vm.ExecuteCommand.ExecuteAsync(image);
        if (!vm.CanPin || string.IsNullOrWhiteSpace(vm.Result)) throw new InvalidDataException();
        Mark("imageTranslated");
        await vm.ReExecuteCommand.ExecuteAsync(null);
        if (!vm.CanPin || string.IsNullOrWhiteSpace(vm.Result)) throw new InvalidDataException();
        Mark("retried");
        var pin = (STranslate.Controls.IconButton)source.FindName("PART_PinButton");
        pin.Command!.Execute(null);
        if (source.IsVisible) throw new InvalidOperationException();
        _closed.Add(new WeakReference(source));
    }

    private static async Task VerifyLayoutAsync(MainWindow main, Settings settings)
    {
        main.Show();
        await Idle();
        var window = new SettingsWindow();
        window.Show();
        await Idle();
        var legacy = Get<ServiceManager>().AllServices.First(s => s.MetaData is
            { IsPrePlugin: false, AssemblyName: "STranslate.Plugin.Translate.GoogleWebsite", Version: "1.0.0" });
        await CheckSettingsPageAsync(window, "TranslatePage", legacy);
        var original = settings.ColorScheme;
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark, ElementTheme.Light })
        {
            settings.ColorScheme = theme;
            await Idle();
            if (ThemeManager.GetActualTheme(main) != theme || ThemeManager.GetActualTheme(window) != theme)
                throw new InvalidDataException();
        }
        settings.ColorScheme = original;
        window.Close();
        main.Hide();
        await Idle();
        Console.WriteLine("旧社区插件设置页及主窗口、设置窗口的浅色和深色主题通过。");
    }

    private static async Task CheckSettingsPageAsync(SettingsWindow window, string page, Service selected,
        SettingsLifetime? lifetime = null)
    {
        window.Navigate(page, selectedService: selected);
        await Idle();
        var content = CurrentPage(window);
        if (content.DataContext is not IServiceSelectionViewModel vm || vm.SelectedItem != selected ||
            vm.GetType().GetProperty("SettingUI")!.GetValue(vm) is not Control control)
            throw new InvalidDataException();
        lifetime?.Visit(window, content, control);
    }

    private async Task SettingsAsync(string settingsScenario)
    {
        var window = new SettingsWindow();
        var first = CollectPages && _closed.Count == 0;
        if (first) Mark("settingsCreated");
        if (mode == "render") await ShowSettingsAsync(window);
        else await ShowAsync(window, waitForFrame: first);
        if (first) Mark("settingsFrame");
        var services = Get<ServiceManager>().AllServices.ToDictionary(s => s.ServiceID);
        var config = Get<ServiceSettings>();
        var ordered = config.OcrSvcDatas.Concat(config.TranSvcDatas).Select(d => services[d.SvcID]);
        foreach (var name in SettingsLifetime.Services(settingsScenario))
        {
            var selected = ordered.First(s => s.MetaData.AssemblyName == $"STranslate.Plugin.{name}" &&
                (SettingsLifetime.IsLegacy(settingsScenario) ? !s.MetaData.IsPrePlugin && s.MetaData.Version == "1.0.0" : s.MetaData.IsPrePlugin));
            await CheckSettingsPageAsync(window, name.StartsWith("Ocr.") ? "OcrPage" : "TranslatePage", selected, _settingsLifetime);
        }
        if (mode == "render" && _closed.Count == 0)
            _interaction = await RenderInteraction.MeasureAsync(window);
        window.Close();
        _settingsLifetime?.Closed(window);
        _closed.Add(new WeakReference(window));
    }

    private static FrameworkElement CurrentPage(SettingsWindow window) =>
        (FrameworkElement)((ContentControl)window.FindName("RootFrame")).Content;

    private async Task HistoryAsync()
    {
        var window = new SettingsWindow();
        window.Navigate("HistoryPage");
        await ShowAsync(window);
        var vm = (HistoryViewModel)CurrentPage(window).DataContext;
        // 同一探针运行于旧版（搜索全量、同步选中）和分页版（异步读详情）。
        var detailTask = typeof(HistoryViewModel).GetProperty("DetailLoadTask", BindingFlags.NonPublic | BindingFlags.Instance);
        await WaitForRows(vm, 20);
        Mark("firstPage");
        vm.SearchText = BaselineSamples.Query;
        await WaitForRows(vm, detailTask == null ? BaselineSamples.Rows / 10 : 20, filtered: true);
        Mark("search");
        var selected = new List<HistoryModel>();
        foreach (var id in new[] { 2350, 2340, 2330 })
        {
            var item = vm.HistoryItems.Single(x => x.Id == id);
            vm.SelectedListItem = item;
            if (detailTask != null) await (Task)detailTask.GetValue(vm)!;
            await Idle();
            if (vm.SelectedItem is not { Data.Count: > 0 } detail || detail.Id != id ||
                (detailTask == null && detail != item)) throw new InvalidDataException();
            selected.Add(item);
            Mark($"select{id}");
        }
        // 保留当前行，再补选其余两行。分页版的选择集合里只有摘要。
        foreach (var row in selected)
            if (!vm.SelectedItems.Contains(row)) vm.SelectedItems.Add(row);
        if (vm.SelectedItems.Count != selected.Count) throw new InvalidDataException();
        await ExportHistoryAsync(vm, Path.Combine(DataLocation.CacheDirectory, "3.csv"), true, true);
        Mark("selectedCsv");
        // 流式导出的读取和写入交错进行，只有旧版存在独立的 readAll 时点。
        await ExportHistoryAsync(vm, Path.Combine(DataLocation.CacheDirectory, $"{BaselineSamples.Rows}.csv"),
            false, true, () => Mark("readAll"));
        Mark("allCsv");
        window.Close();
        _closed.Add(new WeakReference(window));
    }

    private static Func<string?, string> HistoryLanguage(HistoryViewModel vm) =>
        typeof(HistoryViewModel).GetMethod("GetLanguageDisplayName", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<string?, string>>(vm);

    private static async Task ExportHistoryAsync(HistoryViewModel vm, string path, bool selectedOnly, bool details,
        Action? readAll = null)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        if (typeof(HistoryViewModel).GetMethod("ExportToFileAsync", flags) is { } stream)
        {
            var export = stream.CreateDelegate<Func<string, IReadOnlyList<long>?, bool, CancellationToken, Task<bool>>>(vm);
            var ids = selectedOnly ? vm.SelectedItems.Cast<HistoryModel>().Select(row => row.Id).Distinct().ToArray() : null;
            if (!await export(path, ids, details, CancellationToken.None)) throw new InvalidDataException();
            return;
        }

        List<HistoryModel> rows;
        if (selectedOnly)
        {
            // 5.2 先按选择顺序批量取详情。更早版本选中项本身就包含详情。
            rows = typeof(HistoryViewModel).GetMethod("GetSelectedDetailsAsync", flags) is { } load
                ? await load.CreateDelegate<Func<Task<List<HistoryModel>?>>>(vm)() ?? throw new InvalidDataException()
                : vm.SelectedItems.Cast<HistoryModel>().ToList();
            if (rows.Count != vm.SelectedItems.Count || rows.Any(row => row.Data.Count == 0))
                throw new InvalidDataException();
        }
        else
        {
            rows = Get<SqlService>().GetData().ToList();
            if (rows.Count != BaselineSamples.Rows || rows.Sum(row => row.Data.Count) != BaselineSamples.Results)
                throw new InvalidDataException();
            readAll?.Invoke();
        }
        var csv = HistoryCsvHelper.BuildCsv(rows, HistoryLanguage(vm), details);
        await File.WriteAllTextAsync(path, csv, HistoryCsvHelper.Utf8BomEncoding);
    }

    private static async Task WaitForRows(HistoryViewModel vm, int count, bool filtered = false)
    {
        var timer = Stopwatch.StartNew();
        // 搜索防抖期间仍可能展示未过滤的 20 条，不能仅比较行数。
        while (vm.HistoryItems.Count() != count ||
            filtered && !vm.HistoryItems.All(row => row.SourceText.Contains(BaselineSamples.Query, StringComparison.Ordinal)))
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException();
            await Task.Delay(10);
        }
        await Idle();
    }
}
