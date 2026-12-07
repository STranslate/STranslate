using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Serilog.Extensions.Logging;
using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Text.Json;
using BigModel = STranslate.Plugin.Translate.BigModel.Main;
using OpenAI = STranslate.Plugin.Translate.OpenAI.Main;
using OpenAIOcr = STranslate.Plugin.Ocr.OpenAI.Main;
using OpenAISettings = STranslate.Plugin.Translate.OpenAI.Settings;

namespace STranslate.Tests;

public class LegacyPromptMigrationTests : IDisposable
{
    private const string OldSettings = """
        {
          "Model": "old-model",
          "Prompts": [
            {"Name":"翻译","Items":[{"role":"user","content":"first"}],"IsEnabled":false},
            {"Name":"翻译","Items":[{"role":"system","content":"rule\r\n"},
             {"role":"assistant","content":"example"},{"role":"user","content":"  $content  "}],"IsEnabled":true},
            {"Name":"总结","Items":[{"role":"user","content":"summary"}],"IsEnabled":true}
          ]
        }
        """;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("STranslate_PromptMigration_");
    private string LibraryFile => Path.Combine(_directory.FullName, "library.json");
    private string ServiceFile => Path.Combine(_directory.FullName, "source.json");
    private string LogFile => Path.Combine(_directory.FullName, "migration.log");
    private PluginMetaData MetaData => new()
    {
        PluginID = "openai", Name = "OpenAI", PluginType = typeof(OpenAI),
        PluginSettingsDirectoryPath = _directory.FullName
    };

    public void Dispose() => _directory.Delete(true);

    private SerilogLoggerFactory CreateLogFactory() => new(new LoggerConfiguration()
        .WriteTo.File(LogFile, outputTemplate: "{Level:u3} {Message:lj}{NewLine}").CreateLogger(), dispose: true);

    [Theory]
    [InlineData(null, "主配置")]
    [InlineData("{}", "配置备份 (.bak)")]
    [InlineData("{", "配置备份 (.bak)")]
    public void AutomaticMigrationLogsCommittedCountAndSourceOnce(string? primary, string expectedSource)
    {
        File.WriteAllText(ServiceFile, primary ?? OldSettings);
        if (primary != null) File.WriteAllText(ServiceFile + ".bak", OldSettings);
        using (var logs = CreateLogFactory())
        {
            for (var startup = 0; startup < 2; startup++)
            {
                var library = new PromptLibrary(LibraryFile);
                using var selection = new ServicePromptSelection(library, "source", PromptKind.Text, "工作用",
                    logs.CreateLogger(nameof(ServiceManager)));
                var context = new PluginContext(MetaData, "source") { PromptSelection = selection };
                context.LoadSettingStorage<OpenAISettings>();
            }
        }
        var entry = Assert.Single(File.ReadAllLines(LogFile));
        Assert.Contains("INF 旧提示词迁移完成", entry);
        Assert.Contains("工作用（source）", entry);
        Assert.Contains($"来源 {expectedSource}", entry);
        Assert.Contains("迁入 3 条", entry);
        Assert.DoesNotContain("$content", entry);
    }

    [Fact]
    public void PluginMigrationLogsFailedWriteAndOnlyOneSuccessfulRetry()
    {
        var library = new PromptLibrary(LibraryFile);
        library.Select("other", PromptKind.Text, "polish");
        var prompts = new[] { new Prompt("术语", [new("user", "private prompt body")], true) };
        using (var logs = CreateLogFactory())
        using (var selection = new ServicePromptSelection(library, "source", PromptKind.Text, "工作用",
            logs.CreateLogger(nameof(ServiceManager))))
        {
            ILegacyPromptMigration migration = selection;
            using (File.Open(LibraryFile, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<IOException>(() => migration.MigrateLegacyPrompts(prompts));
            migration.MigrateLegacyPrompts(prompts);
            migration.MigrateLegacyPrompts(prompts);
        }
        Assert.Collection(File.ReadAllLines(LogFile),
            warning => Assert.Contains("WRN 旧提示词迁移失败", warning),
            success =>
            {
                Assert.Contains("INF 旧提示词迁移完成", success);
                Assert.Contains("来源 插件提供", success);
                Assert.Contains("迁入 1 条", success);
                Assert.DoesNotContain("private prompt body", success);
            });
    }

    [Theory]
    [InlineData(typeof(OpenAI))]
    [InlineData(typeof(BigModel))]
    [InlineData(typeof(OpenAIOcr))]
    public async Task OfficialPluginUsesItsOldSelectionOnTheFirstRequest(Type pluginType)
    {
        using var plugin = (IPlugin)Activator.CreateInstance(pluginType)!;
        var shared = (ISharedPromptPlugin)plugin;
        var oldSettings = shared.PromptKind == PromptKind.Ocr ? OldSettings.Replace("$content", "$target") : OldSettings;
        File.WriteAllText(ServiceFile, oldSettings);
        var library = new PromptLibrary(LibraryFile);
        using var selection = new ServicePromptSelection(library, "source", shared.PromptKind, "工作用");
        shared.PromptSelection = selection;
        var context = new PluginContext(MetaData, "source") { PromptSelection = selection };
        var bodies = new List<JsonElement>();
        plugin.Init(SharedPromptTests.CreateContext(bodies, context));

        Assert.Equal(["翻译(工作用)", "翻译(工作用)_1", "总结(工作用)"],
            selection.Prompts.TakeLast(3).Select(p => p.Name));
        Assert.Equal("翻译(工作用)_1", selection.SelectedPrompt.Name);
        Assert.Equal(oldSettings, File.ReadAllText(ServiceFile));

        if (plugin is ITranslatePlugin translate)
        {
            var operation = new TranslationResultCoordinator(key => key)
                .BeginAutomaticOperation("input text", LangEnum.English, LangEnum.ChineseSimplified, default);
            Assert.True(operation.TryPrepare(translate));
            var result = await operation.TranslateAsync(translate, operation.SourceLang, operation.TargetLang);
            Assert.Equal("ok", result.Text);
        }
        else
        {
            var request = new OcrRequest([1, 2, 3], LangEnum.English) { Prompt = selection.SelectedPrompt };
            var result = await ((IOcrPlugin)plugin).RecognizeAsync(request, default);
            Assert.Equal("ok", result.Text);
        }
        var messages = Assert.Single(bodies).GetProperty("messages");
        Assert.Equal(["system", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("rule\r\n", messages[0].GetProperty("content").GetString());
        Assert.Equal("example", messages[1].GetProperty("content").GetString());
        var userContent = messages[2].GetProperty("content");
        if (shared.PromptKind == PromptKind.Ocr)
        {
            Assert.Equal("  English  ", userContent[0].GetProperty("text").GetString());
            Assert.Equal("data:image/png;base64,AQID", userContent[1].GetProperty("image_url").GetProperty("url").GetString());
        }
        else
            Assert.Equal("  input text  ", userContent.GetString());

        context.SaveSettingStorage<object>();
        using var saved = JsonDocument.Parse(File.ReadAllText(ServiceFile));
        Assert.False(saved.RootElement.TryGetProperty("Prompts", out _));
        Assert.Equal("old-model", saved.RootElement.GetProperty("Model").GetString());
        Assert.Equal(selection.SelectedPromptId, new PromptLibrary(LibraryFile).GetSelected("source", shared.PromptKind).Id);
    }

    [Fact]
    public void BackupOnlyRestoresPromptsAndExistingSelectionWins()
    {
        File.WriteAllText(ServiceFile, """{"Model":"new-model","ApiKey":"new-key"}""");
        File.WriteAllText(ServiceFile + ".bak", OldSettings);
        var library = new PromptLibrary(LibraryFile);
        library.Select("source", PromptKind.Text, "polish");
        using var selection = new ServicePromptSelection(library, "source", PromptKind.Text, "工作用");
        var context = new PluginContext(MetaData, "source") { PromptSelection = selection };
        var settings = context.LoadSettingStorage<OpenAISettings>();
        Assert.Equal("new-model", settings.Model);
        Assert.Equal("new-key", settings.ApiKey);
        Assert.Equal("polish", selection.SelectedPromptId);
        var removed = selection.Prompts.Single(p => p.Name == "翻译(工作用)");
        library.Delete(removed);

        var reopened = new PromptLibrary(LibraryFile);
        using var renamed = new ServicePromptSelection(reopened, "source", PromptKind.Text, "新名字");
        new PluginContext(MetaData, "source") { PromptSelection = renamed }.LoadSettingStorage<OpenAISettings>();
        Assert.Equal(selection.Prompts.Select(p => p.Id), renamed.Prompts.Select(p => p.Id));
        Assert.DoesNotContain(renamed.Prompts, p => p.Id == removed.Id);
        Assert.Equal("polish", renamed.SelectedPromptId);
    }

    [Fact]
    public void NamesAreReservedPerKindAndServicesKeepIndependentIds()
    {
        var library = new PromptLibrary(LibraryFile);
        var legacy = new Prompt("术语", [new("user", "$content")]);
        using var first = new ServicePromptSelection(library, "one", PromptKind.Text, "OpenAI");
        using var second = new ServicePromptSelection(library, "two", PromptKind.Text, "OPENAI");
        using var ocr = new ServicePromptSelection(library, "image", PromptKind.Ocr, "OpenAI");
        ((ILegacyPromptMigration)first).MigrateLegacyPrompts([legacy]);
        Assert.Equal("translate", first.SelectedPromptId);
        legacy.IsEnabled = true;
        second.MigrateLegacyPrompts([legacy, legacy]);
        ocr.MigrateLegacyPrompts([legacy]);

        Assert.Equal("术语(OPENAI)_1", second.SelectedPrompt.Name);
        Assert.Equal("术语(OPENAI)_2", second.Prompts[^1].Name);
        Assert.Equal("术语(OpenAI)", ocr.SelectedPrompt.Name);
        Assert.NotEqual(first.Prompts.Single(p => p.Name == "术语(OpenAI)").Id, second.SelectedPromptId);
    }

    [Fact]
    public void FailedLibraryWriteKeepsRecoveredPayloadEvenAfterAnotherSettingsSave()
    {
        File.WriteAllText(ServiceFile, """{"Model":"new-model"}""");
        File.WriteAllText(ServiceFile + ".bak", OldSettings);
        var library = new PromptLibrary(LibraryFile);
        library.Select("other", PromptKind.Text, "polish");
        using var selection = new ServicePromptSelection(library, "source", PromptKind.Text, "工作用");
        var storage = new PluginStorage<OpenAISettings>(MetaData, "source");
        var settings = storage.Load();
        using (File.Open(LibraryFile, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => storage.MigrateLegacyPrompts(selection, settings));
        Assert.False(selection.HasMigratedLegacyPrompts);
        Assert.DoesNotContain(selection.Prompts, p => p.Name.Contains("工作用"));
        settings.Model = "latest-model";
        storage.Save();
        using (var saved = JsonDocument.Parse(File.ReadAllText(ServiceFile)))
            Assert.Equal(3, saved.RootElement.GetProperty("Prompts").GetArrayLength());

        var context = new PluginContext(MetaData, "source") { PromptSelection = selection };
        Assert.Equal("latest-model", context.LoadSettingStorage<OpenAISettings>().Model);
        Assert.Equal("翻译(工作用)_1", selection.SelectedPrompt.Name);
        context.LoadSettingStorage<OpenAISettings>();
        Assert.Equal(3, selection.Prompts.Count(p => p.Name.Contains("工作用")));
    }

    [Fact]
    public void SettingsSaveRecoversTemporarilyLockedBackupBeforeRotatingIt()
    {
        File.WriteAllText(ServiceFile, """{"Model":"new-model"}""");
        File.WriteAllText(ServiceFile + ".bak", OldSettings);
        var library = new PromptLibrary(LibraryFile);
        using var selection = new ServicePromptSelection(library, "source", PromptKind.Text, "工作用");
        var storage = new PluginStorage<OpenAISettings>(MetaData, "source");
        var settings = storage.Load();
        using (File.Open(ServiceFile + ".bak", FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => storage.MigrateLegacyPrompts(selection, settings));

        settings.Model = "latest-model";
        storage.Save();
        var context = new PluginContext(MetaData, "source") { PromptSelection = selection };
        Assert.Equal("latest-model", context.LoadSettingStorage<OpenAISettings>().Model);
        Assert.Equal("翻译(工作用)_1", selection.SelectedPrompt.Name);
    }

    [Fact]
    public void EmptyLegacyListTakesPrecedenceOverBackupAndPrivateSettingsOptOut()
    {
        File.WriteAllText(ServiceFile, OldSettings);
        var library = new PromptLibrary(LibraryFile);
        using var selection = new ServicePromptSelection(library, "source", PromptKind.Text);
        var context = new PluginContext(MetaData, "source") { PromptSelection = selection };
        var privateSettings = context.LoadSettingStorage<PrivateSettings>();
        Assert.Equal(3, privateSettings.Prompts.Count);
        Assert.False(selection.HasMigratedLegacyPrompts);

        File.Copy(ServiceFile, ServiceFile + ".bak");
        File.WriteAllText(ServiceFile, """{"Prompts":[]}""");
        var count = selection.Prompts.Count;
        context.LoadSettingStorage<OpenAISettings>();
        Assert.True(selection.HasMigratedLegacyPrompts);
        Assert.Equal(count, selection.Prompts.Count);
        Assert.Equal("translate", selection.SelectedPromptId);
    }

    [Fact]
    public void DuplicatingMigratedServiceInheritsSelectionBeforeReadingCopiedOldSettings()
    {
        File.WriteAllText(ServiceFile, OldSettings);
        var library = new PromptLibrary(LibraryFile);
        using var selection = new ServicePromptSelection(library, "source", PromptKind.Text, "工作用");
        var source = new Service
        {
            MetaData = MetaData, ServiceID = "source", DisplayName = "工作用", IsEnabled = true,
            Plugin = new OpenAI { PromptSelection = selection },
            Context = new PluginContext(MetaData, "source") { PromptSelection = selection }
        };
        source.Initialize();
        var settings = new ServiceSettings { TranSvcDatas = [new("source", "工作用", true)] };
        settings.SetStorage(new NoOpServiceStorage());
        var manager = new ServiceManager(null!, settings, NullLogger<ServiceManager>.Instance, library);
        var count = selection.Prompts.Count;
        var copy = Assert.IsType<Service>(manager.DuplicateService(source, ServiceType.Translation));

        Assert.Equal(selection.SelectedPromptId, ((ISharedPromptPlugin)copy.Plugin).PromptSelection.SelectedPromptId);
        Assert.True(new PromptLibrary(LibraryFile).HasMigratedLegacyPrompts(copy.ServiceID));
        Assert.Equal(count, selection.Prompts.Count);
        manager.RemoveService(copy, ServiceType.Translation);
        Assert.False(library.HasMigratedLegacyPrompts(copy.ServiceID));
    }

    private sealed class NoOpServiceStorage : AppStorage<ServiceSettings>
    {
        public override void Save() { }
    }

    private sealed class PrivateSettings
    {
        public List<Prompt> Prompts { get; set; } = [];
    }
}
