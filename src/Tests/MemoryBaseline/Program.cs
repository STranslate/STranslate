using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using STranslate.Core;
using STranslate.Plugin;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace MemoryBaseline;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--render", var renderer, var scene, var renderInputs, var snapshotFile, var renderZip, var reportFile])
            {
                using var config = OpenSnapshot(snapshotFile);
                return CheckPackage(config, renderZip, Path.GetFullPath(renderInputs),
                    render: new RenderCapture(renderer, scene, Path.GetFullPath(reportFile))) ? 0 : 1;
            }
            if (args is ["--render-child", var childRenderer, var childScene, var childInputs])
            {
                RenderCapture.CheckArguments(childRenderer, childScene);
                Assembly.SetEntryAssembly(typeof(Constant).Assembly);
                RuntimeHelpers.RunModuleConstructor(typeof(Constant).Module.ModuleHandle);
                bool RunRendering()
                {
                    if (childRenderer == "software")
                        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    return ScenarioRun.Execute("render", childScene, childInputs, renderer: childRenderer);
                }
                // 本机 OCR 在独立桌面上会异常退出，图片场景沿用离线基线的窗口遮蔽流程。
                var success = childScene is "C20" or "C50" ? TestDesktop.Run(RunRendering) : RunRendering();
                return success ? 0 : 1;
            }
            if (args is ["--render-summary", .. var renderFiles])
            {
                RenderReport.Summarize(renderFiles.Select(RenderReport.Read).ToArray(), Console.Out);
                return 0;
            }
            if (args is ["--inspect"] or ["--inspect", _] or ["--scenario", _, _, _] or ["--scenario", _, _, _, _] or
                ["--layout", "portable" or "roaming" or "settings-ui" or "pages" or "pages-scan" or "row-animations" or "service-views" or "header-actions" or "icons" or "warmup" or "image-display" or "languages"] or
                ["--layout", "services-eager" or "services-lazy" or "services-upgraded"] or
                ["--layout", "plugins-eager" or "plugins-deferred" or "history-json" or "history-pages", _] or
                ["--layout", "warmup", "full" or "minimal" or "deferred"] ||
                args is ["--layout", var rowCase] && RowCase.All.Any(c => c.Name == rowCase))
            {
                if (args[0] == "--scenario")
                {
                    ScenarioReport.CheckArguments(args[1], args[2], args.ElementAtOrDefault(4));
                    if (args[1] is "trace" or "native" && Console.ReadLine() != "start") return 1;
                }
                if (args[0] != "--inspect") Assembly.SetEntryAssembly(typeof(Constant).Assembly);
                // 旧包的依赖由 Costura 模块初始化器解析，须先于 Inspect 的 JIT 编译执行。
                RuntimeHelpers.RunModuleConstructor(typeof(Constant).Module.ModuleHandle);
                if (args[0] == "--layout")
                {
                    if (args[1] == "history-json")
                    {
                        CheckIsolation();
                        HistoryJsonCheck.Run(args[2]);
                        return 0;
                    }
                    if (args[1] is "plugins-eager" or "plugins-deferred" or "history-pages")
                        return TestDesktop.Run(() => ScenarioRun.Execute("layout", args[1], args[2])) ? 0 : 1;
                    return TestDesktop.Run(() => ScenarioRun.Execute("layout", args[1], "", args.ElementAtOrDefault(2))) ? 0 : 1;
                }
                if (args[0] == "--scenario")
                {
                    bool Run() => ScenarioRun.Execute(args[1], args[2], args[3], args.ElementAtOrDefault(4));
                    var success = args[2] == "BOnline" ? TestDesktop.Run(Run) : Run();
                    return success ? 0 : 1;
                }
                return Inspect(args.ElementAtOrDefault(1)) ? 0 : 1;
            }

            if (args is ["--prepare", var directory])
            {
                BaselineSamples.Create(directory);
                Console.WriteLine($"样本 SHA-256 {BaselineSamples.Verify(directory)}");
                return 0;
            }

            if (args is ["--compare", var samples, var profile, var original, var previous, var candidate])
            {
                using var config = OpenSnapshot(profile);
                return Compare(config, Path.GetFullPath(samples), original, previous, candidate) ? 0 : 1;
            }

            if (args is ["--measure", var mode, var scenario, var inputs, var settings, var package, var output, ..] && args.Length <= 8)
            {
                // 复核按快照原文件匹配。加密快照只计算密文指纹，读取期间禁止改写。
                using var source = mode == "natural" && (scenario is "A" or "B" or "BOnline" || ScenarioReport.IsIdleScenario(scenario))
                    ? File.OpenRead(settings) : null;
                var snapshotHash = source == null ? null : Convert.ToHexString(SHA256.HashData(source));
                using var config = OpenSnapshot(settings);
                var capture = new ProcessCapture(mode, scenario, Path.GetFullPath(output), args.ElementAtOrDefault(7), snapshotHash);
                return CheckPackage(config, package, Path.GetFullPath(inputs), capture: capture) ? 0 : 1;
            }

            if (args is ["--review-residency", .. var residencyFiles])
                return ResidencyReview.Verify(residencyFiles.Select(ScenarioReport.Read).ToArray(), Console.Out) ? 0 : 1;

            if (args is ["--summary", .. var files])
            {
                var reports = files.Select(ScenarioReport.Read).ToArray();
                foreach (var (name, value) in ScenarioReport.Summarize(reports))
                    Console.WriteLine($"{name} | {value}");
                return 0;
            }

            if (args is ["--verify-settings", .. var results])
                return SettingsLifetime.Verify(results.Select(ScenarioReport.Read).ToArray(), Console.Out) ? 0 : 1;

            if (args is ["--verify-history-json", var historySamples, var historySnapshot, var historyZip])
            {
                using var config = OpenSnapshot(historySnapshot);
                return CheckPackage(config, historyZip, Path.GetFullPath(historySamples), layout: "history-json") ? 0 : 1;
            }

            if (args is ["--verify-history-pages", var pageSamples, var pageProfile, var pageZip])
            {
                using var config = OpenSnapshot(pageProfile);
                Console.WriteLine($"样本 SHA-256 {BaselineSamples.Verify(pageSamples)}");
                return CheckPackage(config, pageZip, Path.GetFullPath(pageSamples), layout: "history-pages") ? 0 : 1;
            }

            if (args is ["--verify-plugins", "eager" or "deferred", var replay, var pluginSnapshot, var pluginZip])
            {
                using var config = OpenSnapshot(pluginSnapshot);
                Console.WriteLine($"样本 SHA-256 {BaselineSamples.Verify(replay)}");
                return CheckPackage(config, pluginZip, Path.GetFullPath(replay), layout: "plugins-" + args[1]) ? 0 : 1;
            }

            if (args is ["--verify-services", "eager" or "lazy", var servicesSnapshot, var servicesZip])
            {
                using var config = OpenSnapshot(servicesSnapshot);
                return CheckPackage(config, servicesZip, layout: "services-" + args[1]) ? 0 : 1;
            }

            if (args is ["--verify-pages", "explicit" or "scan", var pageSnapshot, var pagePackage])
            {
                using var config = OpenSnapshot(pageSnapshot);
                return CheckPackage(config, pagePackage, layout: args[1] == "scan" ? "pages-scan" : "pages") ? 0 : 1;
            }

            if (args is ["--verify-settings-ui", var snapshotPath, var release])
            {
                using var config = OpenSnapshot(snapshotPath);
                return CheckPackage(config, release, layout: "settings-ui") ? 0 : 1;
            }

            if (args is ["--verify-rows", var rowSnapshot, var rowPackage])
            {
                using var config = OpenSnapshot(rowSnapshot);
                var rowsPassed = true;
                // 每个组合单独启动，保留所有失败组的计数。
                foreach (var test in RowCase.All)
                    rowsPassed &= CheckPackage(config, rowPackage, layout: test.Name);
                return rowsPassed ? 0 : 1;
            }

            if (args is ["--verify-row-animations", var animationSnapshot, var animationPackage])
            {
                using var config = OpenSnapshot(animationSnapshot);
                return CheckPackage(config, animationPackage, layout: "row-animations") ? 0 : 1;
            }

            if (args is ["--verify-service-views", var serviceSnapshot, var servicePackage])
            {
                using var config = OpenSnapshot(serviceSnapshot);
                return CheckPackage(config, servicePackage, layout: "service-views") ? 0 : 1;
            }

            if (args is ["--verify-header-actions", var headerSnapshot, var headerPackage])
            {
                using var config = OpenSnapshot(headerSnapshot);
                return CheckPackage(config, headerPackage, layout: "header-actions") ? 0 : 1;
            }

            if (args is ["--verify-languages", var languageSnapshot, var languagePackage])
            {
                using var config = OpenSnapshot(languageSnapshot);
                return CheckPackage(config, languagePackage, layout: "languages") ? 0 : 1;
            }

            if (args is ["--verify-image-display", var imageSnapshot, var imagePackage])
            {
                using var config = OpenSnapshot(imageSnapshot);
                return CheckPackage(config, imagePackage, layout: "image-display") ? 0 : 1;
            }

            if (args is ["--verify-icons", var iconSnapshot, var iconPackage])
            {
                using var config = OpenSnapshot(iconSnapshot);
                return CheckPackage(config, iconPackage, layout: "icons") ? 0 : 1;
            }

            if (args is ["--verify-warmup", var warmSnapshot, var warmPackage])
            {
                using var config = OpenSnapshot(warmSnapshot);
                foreach (var strategy in new string?[] { null, "full", "minimal", "deferred" })
                    if (!CheckPackage(config, warmPackage, layout: "warmup", warmup: strategy)) return 1;
                return 0;
            }

            if (args is ["--analyze", var report])
                return TraceAnalysis.Analyze(report) ? 0 : 1;

            if (args is ["--analyze-native", var nativeReport, ..] && args.Length <= 3)
            {
                NativeAnalysis.Analyze(nativeReport, Console.Out, args.ElementAtOrDefault(2));
                return 0;
            }

            if (args is ["--verify-layout", var backup, _, ..])
            {
                using var config = OpenSnapshot(backup);
                for (var i = 2; i < args.Length; i++)
                {
                    foreach (var layout in new[] { "portable", "roaming" })
                    {
                        Console.WriteLine($"发布包 {i - 1} / {layout}");
                        if (!CheckPackage(config, args[i], layout: layout)) return 1;
                    }
                }
                return 0;
            }

            if (args.Length < 2 || args[0].StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("用法：MemoryBaseline <配置快照.zip 或 .zip.dpapi> <便携包.zip> [其他便携包.zip ...]");
                Console.Error.WriteLine("      MemoryBaseline --verify-layout <配置快照> <便携包.zip> [其他便携包.zip ...]");
                Console.Error.WriteLine("      MemoryBaseline --verify-settings-ui <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-pages <explicit|scan> <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-services <eager|lazy> <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-plugins <eager|deferred> <样本目录> <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-history-json <样本目录> <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-history-pages <样本目录> <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-rows <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-row-animations <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-service-views <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-header-actions <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-icons <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-image-display <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-languages <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --verify-warmup <配置快照> <便携包.zip>");
                Console.Error.WriteLine("      MemoryBaseline --prepare <空样本目录>");
                Console.Error.WriteLine("      MemoryBaseline --compare <样本目录> <配置快照> <原版 ZIP> <上次验收 ZIP> <候选 ZIP>");
                Console.Error.WriteLine("      MemoryBaseline --measure <natural|diagnostic|trace|native|va> <A|B|BOnline|C|D|E1080|E4K> <样本目录> <配置快照> <便携包> <新报告.json> [full|minimal|deferred 仅 A/B]");
                Console.Error.WriteLine("      MemoryBaseline --measure natural <IdleB|IdleC|Idle4K> <样本目录> <配置快照> <便携包> <新报告.json>");
                Console.Error.WriteLine("      native 与 va 仅测默认预热的 A、B、C、E1080、E4K。native 生成堆 ETL 和转储，va 记录时点和驻留页，需另外录制 WPR。原始文件仅限本机。");
                Console.Error.WriteLine("      BOnline 在独立桌面测试唤起，向内置翻译服务发送固定样本。B 仍为离线回放。");
                Console.Error.WriteLine("      diagnostic 和 trace 另支持 COcr、COcrPeers、CPeers、CLegacy、CLegacyPeers，Peers 表示遍历自动化树。");
                Console.Error.WriteLine("      MemoryBaseline --verify-settings <COcr、COcrPeers、C、CPeers 各至少三份 diagnostic 报告.json>");
                Console.Error.WriteLine("      MemoryBaseline --summary <同一模式、场景、预热策略、样本和便携包的至少三份报告.json>");
                Console.Error.WriteLine("      MemoryBaseline --review-residency <默认预热、同包同快照同样本的 natural A 和 B 或 BOnline 报告.json，每组至少三份>");
                Console.Error.WriteLine("      MemoryBaseline --analyze <trace 模式的报告.json>");
                Console.Error.WriteLine("      MemoryBaseline --analyze-native <native 或 va 模式的报告.json> [同轮 WPR 虚拟分配.etl，va 必填]");
                Console.Error.WriteLine("      MemoryBaseline --render <default|software> <C20|C50|E1080|E4K> <样本目录> <配置快照> <便携包.zip> <新报告.json>");
                Console.Error.WriteLine("      MemoryBaseline --render-summary <同包、同渲染模式、同场景的至少三份报告.json>");
                return 2;
            }

            using var snapshot = OpenSnapshot(args[0]);
            var passed = true;
            for (var i = 1; i < args.Length; i++)
            {
                Console.WriteLine($"便携包 {i}");
                passed &= CheckPackage(snapshot, args[i]);
            }
            return passed ? 0 : 1;
        }
        catch (Exception ex)
        {
            // 异常消息可能包含服务标识、路径或配置正文。
            Console.Error.WriteLine($"基线检查中断：{ex.GetType().Name}");
            return 2;
        }
    }

    private static ZipArchive OpenSnapshot(string path)
    {
        if (!path.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase))
            return ZipFile.OpenRead(path);

        // 本机冻结的快照只在内存中解密，避免额外留下包含密钥的明文压缩包。
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        return new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
    }

    private static bool Compare(ZipArchive snapshot, string samples, params string[] versions)
    {
        var hash = BaselineSamples.Verify(samples);
        Console.WriteLine($"样本 SHA-256 {hash}");
        var paths = versions.Select(Path.GetFullPath).ToArray();
        var packages = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var runs = packages.ToDictionary(p => p, _ => new List<Dictionary<string, double>>(), StringComparer.OrdinalIgnoreCase);
        // 每轮轮换首个包。初次验收时原版和上次验收版可指向同一文件，共用三轮结果。
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < packages.Length; i++)
            {
                var index = (round + i) % packages.Length;
                var package = packages[index];
                Console.WriteLine($"第 {round + 1} 轮，便携包 {index + 1}");
                if (!CheckPackage(snapshot, package, samples, runs[package])) return false;
            }
        }

        if (BaselineSamples.Verify(samples) != hash) throw new InvalidDataException();
        Console.WriteLine("耗时 ms | 原版 | 上次验收 | 候选 | 候选减原版 | 候选减上次验收");
        foreach (var metric in runs[paths[0]][0].Keys)
        {
            var stats = paths.Select(p => TimingSummary.From(runs[p].Select(run => run[metric]))).ToArray();
            Console.WriteLine($"{metric} | {stats[0]} | {stats[1]} | {stats[2]} | " +
                $"{stats[2].Median - stats[0].Median:F2} | {stats[2].Median - stats[1].Median:F2}");
        }
        return true;
    }

    private static bool CheckPackage(ZipArchive snapshot, string package,
        string? samples = null, List<Dictionary<string, double>>? runs = null, ProcessCapture? capture = null,
        string? layout = null, string? warmup = null, RenderCapture? render = null)
    {
        var root = Directory.CreateTempSubdirectory("STranslate-baseline-");
        try
        {
            ZipFile.ExtractToDirectory(package, root.FullName);
            var current = Path.Combine(root.FullName, "current");
            var portable = Path.Combine(current, "PortableConfig");
            if (!Directory.Exists(portable) || Directory.EnumerateFileSystemEntries(portable).Any())
            {
                Console.Error.WriteLine("需要带空 current/PortableConfig 的便携包。");
                return false;
            }

            var profile = Path.Combine(root.FullName, "profile");
            var roaming = Path.Combine(profile, "AppData", "Roaming");
            if (layout == "roaming")
                Directory.Delete(portable); // 仅移除刚解压并确认过的空目录。
            snapshot.ExtractToDirectory(layout == "roaming" ? Path.Combine(roaming, "STranslate") : portable);
            // 只复制检查程序。宿主、依赖清单和运行时配置均取自本轮发布包。
            File.Copy(typeof(Program).Assembly.Location, Path.Combine(current, "MemoryBaseline.dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = current,
                ArgumentList =
                {
                    "exec", "--runtimeconfig", "STranslate.runtimeconfig.json", "--depsfile", "STranslate.deps.json",
                    "MemoryBaseline.dll"
                },
                Environment = { ["TEMP"] = root.FullName, ["TMP"] = root.FullName }
            };
            if (capture != null) return capture.Run(start, samples!, package);
            if (render != null) return render.Run(start, samples!, package);
            if (layout != null)
            {
                // Windows 仅返回实际存在的特殊文件夹，应用启动时会检查启动项目录。
                Directory.CreateDirectory(Path.Combine(roaming, "Microsoft", "Windows", "Start Menu", "Programs", "Startup"));
                Directory.CreateDirectory(Path.Combine(profile, "Desktop"));
                start.Environment["USERPROFILE"] = profile;
                start.Environment["APPDATA"] = roaming;
                start.Environment["LOCALAPPDATA"] = Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local")).FullName;
                if (layout is "pages" or "pages-scan")
                {
                    start.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
                    start.Environment["AWS_CONFIG_FILE"] = Path.Combine(profile, "aws-config");
                    start.Environment["AWS_SHARED_CREDENTIALS_FILE"] = Path.Combine(profile, "aws-credentials");
                }
                start.Environment["Logging__Console__LogLevel__Default"] = "None";
                start.ArgumentList.Add("--layout");
                start.ArgumentList.Add(layout);
                if (warmup != null) start.ArgumentList.Add(warmup);
            }
            else start.ArgumentList.Add("--inspect");
            if (samples != null) start.ArgumentList.Add(samples);
            if (!RunChild(start, layout == null ? Timeout.Infinite : 60_000)) return false;
            if (layout == "services-lazy")
            {
                // 更新标记由下一进程消费，确保加载新目录时旧程序集已经释放。
                start.ArgumentList[^1] = "services-upgraded";
                return RunChild(start, 60_000);
            }
            if (runs != null)
            {
                var json = File.ReadAllText(Path.Combine(current, "timings.json"));
                runs.Add(JsonSerializer.Deserialize<Dictionary<string, double>>(json) ?? throw new InvalidDataException());
            }
            return true;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static bool RunChild(ProcessStartInfo start, int timeout)
    {
        using var process = Process.Start(start)!;
        if (process.WaitForExit(timeout)) return process.ExitCode == 0;
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        throw new TimeoutException();
    }

    internal static void CheckIsolation(bool roaming = false)
    {
        // 加载服务可能回写配置、清理失效项。若系统未采用临时用户目录，在读写前终止。
        var root = Path.GetTempPath();
        var current = Path.Combine(root, "current");
        var expected = roaming ? Path.Combine(root, "profile", "AppData", "Roaming", "STranslate")
            : Path.Combine(current, "PortableConfig");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), current, StringComparison.OrdinalIgnoreCase) ||
            DataLocation.PortableDataLocationInUse() == roaming ||
            !string.Equals(DataLocation.DataDirectory(), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Inspect(string? samples)
    {
        CheckIsolation();
        // MainWindowWidth 在反序列化时读取 Application.Current，不能启动带系统集成的 App。
        _ = new Application();
        var settings = new AppStorage<Settings>().Load();
        settings.EnsureMainHeaderVisibleActionsInitialized();
        var storage = new AppStorage<ServiceSettings>();
        var config = storage.Load();
        config.SetStorage(storage);
        var registrations = new ServiceCollection()
            .AddLogging()
            .AddSingleton(settings)
            .AddSingleton(config)
            .AddSingleton<PluginManager>()
            .AddSingleton<Internationalization>()
            .AddSingleton<PromptLibrary>()
            .AddSingleton<ServiceManager>();
        if (samples != null)
        {
            registrations.AddSingleton<IHttpClientFactory>(new ReplayClientFactory(samples));
            registrations.AddSingleton<IHttpService, HttpService>();
        }
        using var provider = registrations.BuildServiceProvider();
        Ioc.Default.ConfigureServices(provider);
        var plugins = provider.GetRequiredService<PluginManager>();
        var manager = provider.GetRequiredService<ServiceManager>();
        var passed = LoadAndCheck(settings, config, plugins, manager);
        // 独立配置检查仍须逐个验证插件。自然运行和诊断场景只核对描述，不能污染启动测量。
        if (passed)
        {
            foreach (var service in manager.AllServices) service.Initialize();
            passed = manager.AllServices.All(s => s.IsInitialized);
        }
        if (passed && samples != null)
        {
            var timings = SampleRun.Measure(samples, plugins);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "timings.json"), JsonSerializer.Serialize(timings));
        }
        return passed;
    }

    internal static bool LoadAndCheck(Settings settings, ServiceSettings config, PluginManager plugins, ServiceManager manager,
        PluginLoadCheck? check = null, bool allowBuiltInProfile = false)
    {
        var configured = config.TranSvcDatas.Concat(config.OcrSvcDatas)
            .Concat(config.TtsSvcDatas).Concat(config.VocabularySvcDatas)
            .ToDictionary(s => s.SvcID, s => s.IsEnabled);
        check?.Start();
        plugins.LoadPlugins();
        check?.Record("discovery");
        check?.Start();
        manager.LoadServices();
        check?.Record("services");

        var assembly = typeof(Constant).Assembly;
        var build = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        var embedded = assembly.GetManifestResourceNames().Count(n => n.StartsWith("costura.", StringComparison.OrdinalIgnoreCase));
        var loaded = plugins.AllPluginMetaDatas.ToArray();
        var builtIn = loaded.Count(p => p.IsPrePlugin);
        var services = manager.AllServices.ToDictionary(s => s.ServiceID);
        // 用各版本都提供的类型筛选接口核对配置，避免读取 PluginType 提前加载全部预装程序集。
        var available = plugins.GetPluginMetaDatas<IPlugin>().Select(p => p.PluginID).ToHashSet();
        var matched = configured.Count(pair => services.TryGetValue(pair.Key, out var s) &&
            s.IsEnabled == pair.Value && available.Contains(s.MetaData.PluginID));
        var initialized = services.Values.Count(s => s.IsInitialized);
        var legacy = services.Values.Any(s => s.MetaData is
            { IsPrePlugin: false, AssemblyName: "STranslate.Plugin.Translate.GoogleWebsite", Version: "1.0.0" });
        var translators = plugins.GetPluginMetaDatas<ITranslatePlugin>().Concat(plugins.GetPluginMetaDatas<IDictionaryPlugin>())
            .Select(p => p.PluginID).ToHashSet();
        var translation = services.Values.Where(s => translators.Contains(s.MetaData.PluginID)).ToArray();
        var enabled = translation.Count(s => s.IsEnabled);
        var actions = settings.MainHeaderVisibleActions;
        Console.WriteLine($"STranslate {Constant.Version} {build} / Costura 资源 {embedded} / .NET {Environment.Version}");
        Console.WriteLine($"主题 {settings.ColorScheme} / 渲染 {RenderOptions.ProcessRenderMode} Tier {RenderCapability.Tier >> 16}");
        Console.WriteLine($"插件 {loaded.Length}（预装 {builtIn}，用户 {loaded.Length - builtIn}），旧插件样本 {legacy}");
        Console.WriteLine($"服务 {services.Count}，配置匹配 {matched}/{configured.Count}，已初始化 {initialized}，翻译及词典 {translation.Length}，其中启用 {enabled}");
        Console.WriteLine($"工具栏 {actions.Count}：{string.Join(", ", actions)}");

        // 对应内存优化清单 0.1。操作数相同但顺序或功能变化时，也需重新建立对照。
        var matchingPlugins = loaded.Length == 46 && legacy || allowBuiltInProfile && loaded.Length == 21;
        return build == "Release" && builtIn == 21 && matchingPlugins &&
            configured.Count == 49 && services.Count == 49 && matched == 49 &&
            translation.Length == 35 && enabled == 7 && actions.SequenceEqual([
                MainHeaderActions.ClipboardMonitor, MainHeaderActions.AutoTranslate, MainHeaderActions.Ocr,
                MainHeaderActions.ImageTranslate, MainHeaderActions.ScreenshotTranslate,
                MainHeaderActions.ServiceSwitcher, MainHeaderActions.HistoryNavigation
            ]);
    }
}
