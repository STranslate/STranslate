using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using STranslate.Core;
using STranslate.Plugin;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
            if (args is ["--inspect"])
            {
                // 旧包的依赖由 Costura 模块初始化器解析，须先于 Inspect 的 JIT 编译执行。
                RuntimeHelpers.RunModuleConstructor(typeof(Constant).Module.ModuleHandle);
                return Inspect() ? 0 : 1;
            }

            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法：MemoryBaseline <配置快照.zip 或 .zip.dpapi> <便携包.zip> [其他便携包.zip ...]");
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

    private static bool CheckPackage(ZipArchive snapshot, string package)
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

            snapshot.ExtractToDirectory(portable);
            // 只复制检查程序。宿主、依赖清单和运行时配置均取自本轮发布包。
            File.Copy(typeof(Program).Assembly.Location, Path.Combine(current, "MemoryBaseline.dll"));
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = current,
                ArgumentList =
                {
                    "exec", "--runtimeconfig", "STranslate.runtimeconfig.json", "--depsfile", "STranslate.deps.json",
                    "MemoryBaseline.dll", "--inspect"
                },
                Environment = { ["TEMP"] = root.FullName, ["TMP"] = root.FullName }
            };
            using var process = Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Inspect()
    {
        // 加载服务可能回写配置、清理失效项。禁止直接在漫游目录或现用便携目录中运行。
        var expected = Path.Combine(Path.GetTempPath(), "current", "PortableConfig");
        if (!DataLocation.PortableDataLocationInUse() ||
            !string.Equals(DataLocation.DataDirectory(), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();

        // MainWindowWidth 在反序列化时读取 Application.Current，不能启动带系统集成的 App。
        _ = new Application();
        var settings = new AppStorage<Settings>().Load();
        settings.EnsureMainHeaderVisibleActionsInitialized();
        var storage = new AppStorage<ServiceSettings>();
        var config = storage.Load();
        config.SetStorage(storage);
        var configured = config.TranSvcDatas.Concat(config.OcrSvcDatas)
            .Concat(config.TtsSvcDatas).Concat(config.VocabularySvcDatas)
            .ToDictionary(s => s.SvcID, s => s.IsEnabled);

        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(settings)
            .AddSingleton(config)
            .AddSingleton<PluginManager>()
            .AddSingleton<Internationalization>()
            .AddSingleton<PromptLibrary>()
            .AddSingleton<ServiceManager>()
            .BuildServiceProvider();
        Ioc.Default.ConfigureServices(provider);
        var plugins = provider.GetRequiredService<PluginManager>();
        plugins.LoadPlugins();
        var manager = provider.GetRequiredService<ServiceManager>();
        manager.LoadServices();

        var assembly = typeof(Constant).Assembly;
        var build = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        var embedded = assembly.GetManifestResourceNames().Count(n => n.StartsWith("costura.", StringComparison.OrdinalIgnoreCase));
        var loaded = plugins.AllPluginMetaDatas.ToArray();
        var builtIn = loaded.Count(p => p.IsPrePlugin);
        var services = manager.AllServices.ToDictionary(s => s.ServiceID);
        var matched = configured.Count(pair => services.TryGetValue(pair.Key, out var s) &&
            s.IsInitialized && s.IsEnabled == pair.Value);
        var legacy = services.Values.Any(s => s.MetaData is
            { IsPrePlugin: false, AssemblyName: "STranslate.Plugin.Translate.GoogleWebsite", Version: "1.0.0" });
        var translation = services.Values.Where(s => s.Plugin is ITranslatePlugin or IDictionaryPlugin).ToArray();
        var enabled = translation.Count(s => s.IsEnabled);
        var actions = settings.MainHeaderVisibleActions;
        Console.WriteLine($"STranslate {Constant.Version} {build} / Costura 资源 {embedded} / .NET {Environment.Version}");
        Console.WriteLine($"主题 {settings.ColorScheme} / 渲染 {RenderOptions.ProcessRenderMode} Tier {RenderCapability.Tier >> 16}");
        Console.WriteLine($"插件 {loaded.Length}（预装 {builtIn}，用户 {loaded.Length - builtIn}），旧插件样本 {legacy}");
        Console.WriteLine($"服务 {services.Count}，配置匹配且已初始化 {matched}/{configured.Count}，翻译及词典 {translation.Length}，其中启用 {enabled}");
        Console.WriteLine($"工具栏 {actions.Count}：{string.Join(", ", actions)}");

        // 对应内存优化清单 0.1。操作数相同但顺序或功能变化时，也需重新建立对照。
        return build == "Release" && loaded.Length == 46 && builtIn == 21 && legacy &&
            configured.Count == 49 && services.Count == 49 && matched == 49 &&
            translation.Length == 35 && enabled == 7 && actions.SequenceEqual([
                MainHeaderActions.ClipboardMonitor, MainHeaderActions.AutoTranslate, MainHeaderActions.Ocr,
                MainHeaderActions.ImageTranslate, MainHeaderActions.ScreenshotTranslate,
                MainHeaderActions.ServiceSwitcher, MainHeaderActions.HistoryNavigation
            ]);
    }
}
