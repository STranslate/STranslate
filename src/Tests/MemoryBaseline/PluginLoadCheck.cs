using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace MemoryBaseline;

// 单独进程测量分段成本，程序集枚举和工作集采样不进入自然运行报告。
internal sealed class PluginLoadCheck(Process process)
{
    private long _start;

    internal void Start() => _start = Stopwatch.GetTimestamp();

    internal void Record(string stage)
    {
        var elapsed = Stopwatch.GetElapsedTime(_start);
        var memory = MemorySample.Read(process.SafeHandle);
        var count = AppDomain.CurrentDomain.GetAssemblies().Length;
        Console.WriteLine(FormattableString.Invariant(
            $"{stage} ms={elapsed.TotalMilliseconds:F3} assemblies={count} ws={memory.WorkingSet} private={memory.PrivateWorkingSet}"));
    }

    internal async Task VerifyAsync(PluginManager manager, Settings settings, string samples, bool deferred)
    {
        var plugins = manager.AllPluginMetaDatas.ToArray();
        var builtIn = plugins.Where(p => p.IsPrePlugin).ToArray();
        var target = builtIn.Single(p => p.AssemblyName == "STranslate.Plugin.Translate.BigModel");
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        var loaded = assemblies.Select(a => a.GetName().Name).ToHashSet();
        var count = builtIn.Count(p => loaded.Contains(p.AssemblyName));
        Console.WriteLine($"tray assemblies={assemblies.Length} builtIn={count}");
        if (count != (deferred ? 0 : builtIn.Length) || plugins.Any(p => !p.IsPrePlugin && !loaded.Contains(p.AssemblyName)))
            throw new InvalidDataException();

        // 只使用本地回放客户端和临时配置，不读取用户凭据。
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(target.PluginSettingsDirectoryPath);
        File.WriteAllText(Path.Combine(target.PluginSettingsDirectoryPath, id + ".json"),
            """{"Url":"https://replay.invalid/","ApiKey":"sample.offline"}""");
        var http = new HttpService(new ReplayClientFactory(samples), NullLogger<HttpService>.Instance, settings);
        using var context = new OfflineServices.ReplayContext(target, id, http);
        Start();
        using var plugin = (ITranslatePlugin)target.CreatePluginService();
        plugin.Init(context);
        Record("init");
        var request = new TranslateRequest(BaselineSamples.Input, LangEnum.English, LangEnum.ChineseSimplified)
        {
            Prompt = new SharedPrompt("sample", "回放", PromptKind.Text, [new PromptMessage("user", "$content")])
        };
        var result = new TranslateResult();
        Start();
        await plugin.TranslateAsync(request, result);
        Record("first");
        if (!result.IsSuccess || result.Text != BaselineSamples.Reply) throw new InvalidDataException();

        // 此后才强制加载其余预装插件，核对声明、实际入口和克隆的类型身份。
        foreach (var metadata in builtIn)
        {
            var type = metadata.Clone().PluginType;
            if (type == null || type != metadata.PluginType || !typeof(IPlugin).IsAssignableFrom(type) ||
                type.Assembly.GetName().Name != metadata.AssemblyName)
                throw new InvalidDataException();
        }
        if (deferred) CheckInstall(manager, target);
    }

    private static void CheckInstall(PluginManager manager, PluginMetaData target)
    {
        // 构造不同 ID 的外部包，故意保留错误的预装标志和接口声明，必须由实际类型识别。
        var path = Path.GetFullPath("install.spkg");
        ZipFile.CreateFromDirectory(target.PluginDirectory, path);
        void SetManifest(string id)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
            var entry = zip.GetEntry(Constant.PluginMetaFileName)!;
            JsonNode manifest;
            using (var stream = entry.Open()) manifest = JsonNode.Parse(stream)!;
            manifest["PluginID"] = id;
            manifest["IsPrePlugin"] = true;
            manifest["PluginInterfaces"] = new JsonArray("IOcrPlugin");
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(Constant.PluginMetaFileName).Open());
            writer.Write(manifest.ToJsonString());
        }
        SetManifest(Guid.NewGuid().ToString("N"));
        var installed = manager.InstallPlugin(path);
        if (!installed.Succeeded || installed.NewPlugin is not { IsPrePlugin: false } added ||
            !typeof(ITranslatePlugin).IsAssignableFrom(added.PluginType) ||
            !manager.GetPluginMetaDatas<ITranslatePlugin>().Contains(added) ||
            manager.GetPluginMetaDatas<IOcrPlugin>().Contains(added) || manager.InstallPlugin(path).Succeeded)
            throw new InvalidDataException();

        // 在隔离进程中模拟一个尚未安装的预装 ID，同样的错误声明必须被拒绝，重启扫描要跳过该目录。
        var id = Guid.NewGuid().ToString("N");
        SetManifest(id);
        Constant.PrePluginIDs.Add(id);
        try
        {
            var destination = Path.Combine(Constant.PreinstalledDirectory, Path.GetFileNameWithoutExtension(path));
            if (manager.InstallPlugin(path).Succeeded || !Helper.ShouldDeleteDirectory(destination) ||
                manager.AllPluginMetaDatas.Any(p => p.PluginID == id))
                throw new InvalidDataException();
        }
        finally
        {
            Constant.PrePluginIDs.Remove(id);
        }
    }
}
