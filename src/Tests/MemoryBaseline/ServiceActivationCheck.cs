using STranslate.Core;
using STranslate.Plugin;
using STranslate.Services;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    private static void CheckServiceCount(string scenario, string stage)
    {
        var services = Get<ServiceManager>().AllServices;
        var initialized = services.Count(s => s.IsInitialized);
        var disabled = services.Count(s => !s.IsEnabled && s.IsInitialized);
        Console.WriteLine($"{stage} assemblies={AppDomain.CurrentDomain.GetAssemblies().Length} initialized={initialized} disabled={disabled}");
        if (initialized != (scenario == "services-eager" ? 49 : 0))
            throw new InvalidDataException();
    }

    private static void VerifyServices(string scenario)
    {
        CheckServiceCount(scenario, "tray");
        var config = Get<ServiceSettings>();
        CheckOrder(Get<TranslateService>(), config.TranSvcDatas);
        CheckOrder(Get<OcrService>(), config.OcrSvcDatas);
        CheckOrder(Get<TtsService>(), config.TtsSvcDatas);
        CheckOrder(Get<VocabularyService>(), config.VocabularySvcDatas);
        CheckServiceCount(scenario, "lists");

        // 用同一份内置插件构造更高版本的离线包，跨进程检查更新标记、服务 ID 和原配置。
        const string version = "999.0.0";
        var all = Get<ServiceManager>().AllServices.ToArray();
        var translators = Get<PluginManager>().GetPluginMetaDatas<ITranslatePlugin>().Select(p => p.PluginID).ToHashSet();
        var target = Get<TranslateService>().Services.First(s => !s.IsEnabled && s.MetaData.IsPrePlugin &&
            translators.Contains(s.MetaData.PluginID));
        var file = Path.Combine(target.MetaData.PluginSettingsDirectoryPath, target.ServiceID + ".json");
        var hash = SHA256.HashData(File.ReadAllBytes(file));
        const string fingerprint = "upgrade.sha256";
        if (scenario == "services-lazy")
        {
            File.WriteAllText(fingerprint, target.ServiceID + Convert.ToHexString(hash));
            var package = Path.GetFullPath("upgrade.spkg");
            ZipFile.CreateFromDirectory(target.MetaData.PluginDirectory, package);
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry(Constant.PluginMetaFileName)!;
                JsonNode manifest;
                using (var stream = entry.Open()) manifest = JsonNode.Parse(stream)!;
                manifest["Version"] = version;
                entry.Delete();
                using var writer = new StreamWriter(zip.CreateEntry(Constant.PluginMetaFileName).Open());
                writer.Write(manifest.ToJsonString());
            }
            var plugins = Get<PluginManager>();
            if (!plugins.InstallPlugin(package).RequiredUpgrade ||
                !plugins.UpgradePlugin(target.MetaData, package) || target.IsInitialized)
                throw new InvalidDataException();
            return;
        }

        if (scenario == "services-upgraded" && (target.MetaData.Version != version ||
            File.ReadAllText(fingerprint) != target.ServiceID + Convert.ToHexString(hash)))
            throw new InvalidDataException();

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        var first = target.Plugin;
        var elapsed = Stopwatch.GetElapsedTime(start);
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        if (!target.IsInitialized || first is not ITranslatePlugin || !ReferenceEquals(first, target.Plugin))
            throw new InvalidDataException();
        Console.WriteLine(FormattableString.Invariant($"first ms={elapsed.TotalMilliseconds:F3} allocated={bytes}"));
        foreach (var service in all) service.Initialize();
        if (!all.All(s => s.IsInitialized)) throw new InvalidDataException();
        Console.WriteLine($"all assemblies={AppDomain.CurrentDomain.GetAssemblies().Length} initialized={all.Length}");

        static void CheckOrder(BaseService group, List<ServiceData> expected)
        {
            if (!group.Services.Select(s => s.ServiceID).SequenceEqual(expected.Select(s => s.SvcID)))
                throw new InvalidDataException();
        }
    }
}
