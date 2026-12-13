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

internal sealed class ScenarioRun(string mode, string scenario, string samples)
{
    // 不进入单实例、通知安装、全局热键、后台更新和远程备份流程。
    private sealed class IsolatedApp : App
    {
        protected override void OnStartup(StartupEventArgs e) { }
    }

    private readonly List<Checkpoint> _points = [];
    private readonly List<WeakReference> _closed = [];
    private readonly Process _process = Process.GetCurrentProcess();

    private static T Get<T>() where T : class => Ioc.Default.GetRequiredService<T>();

    public static bool Execute(string mode, string scenario, string samples)
    {
        Program.CheckIsolation();
        var run = new ScenarioRun(mode, scenario, samples);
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
            File.WriteAllText("points.tmp", JsonSerializer.Serialize(run._points));
            File.Move("points.tmp", "points.json");
            var finished = mode != "trace" || Console.ReadLine() == "done";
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
        if (scenario == "D")
            File.Copy(Path.Combine(samples, BaselineSamples.Database), Path.Combine(DataLocation.CacheDirectory, "history.db"));
    }

    private void Mark(string name)
    {
        int? live = _closed.Count == 0 ? null : _closed.Count(w => w.IsAlive);
        if (mode == "natural")
        {
            var memory = MemorySample.Read(_process.SafeHandle);
            _points.Add(new(name, memory.Timestamp, memory, null, null, live));
        }
        else
        {
            _points.Add(new(name, Stopwatch.GetTimestamp(), null, GC.GetGCMemoryInfo().TotalCommittedBytes,
                GC.GetTotalAllocatedBytes(precise: true), live));
        }
    }

    private async Task RunAsync(IsolatedApp app)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var settings = Get<Settings>();
        if (!Program.LoadAndCheck(settings, Get<ServiceSettings>(), Get<PluginManager>(), Get<ServiceManager>()))
            throw new InvalidDataException();
        Mark("services");
        Get<SqlService>().InitializeDB();
        _ = Get<PinnedWindowController>();
        if (scenario == "B")
            OfflineServices.PrepareTranslation(Get<TranslateService>(), settings, samples);
        if (scenario is "E1080" or "E4K")
            OfflineServices.PrepareImageTranslation(Get<TranslateService>(), Get<OcrService>(), settings, Mark);
        var main = new MainWindow { Title = Constant.AppName };
        app.MainWindow = main;
        new WindowInteropHelper(main).EnsureHandle();
        settings.LazyInitialize();
        typeof(MainWindow).GetMethod("PrepareHiddenLayout", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(main, null);
        await Idle();
        if (main.IsVisible || main.FindName("PART_NotifyIcon") is not FrameworkElement { Visibility: Visibility.Visible })
            throw new InvalidOperationException();
        Mark("tray");
        switch (scenario)
        {
            case "A": break;
            case "B":
                await TranslateAsync(main);
                break;
            case "C":
                for (var round = 1; round <= 20; round++)
                {
                    await SettingsAsync();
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
        // Windows 计时器可能略早唤醒，按采样使用的同一时钟确认已等满 60 秒。
        var idle = TimeSpan.FromSeconds(60);
        await Task.Delay(idle);
        while (Stopwatch.GetElapsedTime(_points[^1].Timestamp) < idle)
            await Task.Delay(1);
        await Idle();
        Mark("idle60");
        if (scenario == "B")
        {
            await ShowAsync(main);
            Mark("secondFrame");
        }
        if (mode != "natural")
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Mark("afterGc");
        }
    }

    private static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    // 保留 HWND 和 WPF 布局流程，但不在用户桌面上弹窗或抢焦点。
    private static async Task ShowAsync(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(hwnd, 13, 1, sizeof(int))); // DWMWA_CLOAK
        if (window is not MainWindow)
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
        var results = vm.TranslateService.Services.Where(s => s.IsEnabled)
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
        await ShowAsync(main);
        Mark("firstFrame");
        vm.InputText = input;
        await vm.TranslateCommand.ExecuteAsync(null);
        await Idle();
        Mark("translated");
        foreach (var result in results) result.PropertyChanged -= OnChanged;
        if (first == 0 || results.Any(t => !t.IsSuccess || t.Text.Length == 0) ||
            !results.Any(t => t.Text == BaselineSamples.Reply)) throw new InvalidDataException();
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
        var source = new ImageTranslateCompactWindow();
        source.PlaceForCapture(null, image.Size);
        await ShowAsync(source);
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

    private async Task SettingsAsync()
    {
        var window = new SettingsWindow();
        await ShowAsync(window);
        var services = Get<ServiceManager>().AllServices.ToDictionary(s => s.ServiceID);
        var config = Get<ServiceSettings>();
        var ordered = config.OcrSvcDatas.Concat(config.TranSvcDatas).Select(d => services[d.SvcID]);
        foreach (var name in new[] { "Ocr.OpenAI", "Ocr.Baidu", "Translate.OpenAI", "Translate.BigModel", "Translate.DeepL" })
        {
            var selected = ordered.First(s => s.MetaData.AssemblyName == $"STranslate.Plugin.{name}");
            window.Navigate(name.StartsWith("Ocr.") ? "OcrPage" : "TranslatePage", selectedService: selected);
            await Idle();
            if (Page(window) is not IServiceSelectionViewModel vm || vm.SelectedItem != selected ||
                vm.GetType().GetProperty("SettingUI")!.GetValue(vm) is not Control)
                throw new InvalidDataException();
        }
        window.Close();
        _closed.Add(new WeakReference(window));
    }

    private static object Page(SettingsWindow window) =>
        ((FrameworkElement)((ContentControl)window.FindName("RootFrame")).Content).DataContext;

    private async Task HistoryAsync()
    {
        var window = new SettingsWindow();
        window.Navigate("HistoryPage");
        await ShowAsync(window);
        var vm = (HistoryViewModel)Page(window);
        await WaitForRows(vm, 20);
        Mark("firstPage");
        vm.SearchText = BaselineSamples.Query;
        await WaitForRows(vm, BaselineSamples.Rows / 10);
        Mark("search");
        var selected = new List<HistoryModel>();
        foreach (var id in new[] { 2350, 2340, 2330 })
        {
            var item = vm.HistoryItems.Single(x => x.Id == id);
            vm.SelectedListItem = item;
            await Idle();
            if (vm.SelectedItem != item) throw new InvalidDataException();
            selected.Add(item);
            Mark($"select{id}");
        }
        var language = typeof(HistoryViewModel).GetMethod("GetLanguageDisplayName", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<string?, string>>(vm);
        await ExportAsync(selected, language);
        Mark("selectedCsv");
        var all = Get<SqlService>().GetData().ToList();
        if (all.Count != BaselineSamples.Rows || all.Sum(row => row.Data.Count) != BaselineSamples.Results)
            throw new InvalidDataException();
        Mark("readAll");
        await ExportAsync(all, language);
        Mark("allCsv");
        window.Close();
        _closed.Add(new WeakReference(window));
    }

    private static Task ExportAsync(List<HistoryModel> rows, Func<string?, string> language)
    {
        var csv = HistoryCsvHelper.BuildCsv(rows, language, true);
        return File.WriteAllTextAsync(Path.Combine(DataLocation.CacheDirectory, $"{rows.Count}.csv"), csv, HistoryCsvHelper.Utf8BomEncoding);
    }

    private static async Task WaitForRows(HistoryViewModel vm, int count)
    {
        var timer = Stopwatch.StartNew();
        while (vm.HistoryItems.Count() != count)
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException();
            await Task.Delay(10);
        }
        await Idle();
    }
}
