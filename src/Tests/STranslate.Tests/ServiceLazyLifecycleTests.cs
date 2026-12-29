using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Windows.Controls;
using OpenAI = STranslate.Plugin.Translate.OpenAI.Main;

namespace STranslate.Tests;

public class ServiceLazyLifecycleTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("STranslate_LazyService_");
    private readonly ServiceSettings _settings = new();
    private readonly PromptLibrary _library;
    private readonly ServiceManager _manager;
    private readonly PluginMetaData _meta;
    private string Config => Path.Combine(_meta.PluginSettingsDirectoryPath, "source.json");

    public ServiceLazyLifecycleTests()
    {
        TestPlugin.Reset();
        _settings.SetStorage(new TestStorage(_root, _settings));
        _library = new PromptLibrary(Path.Combine(_root.FullName, "library.json"));
        _manager = new ServiceManager(null!, _settings, NullLogger<ServiceManager>.Instance, _library);
        _meta = new PluginMetaData
        {
            PluginID = "test", Name = "测试插件", PluginType = typeof(TestPlugin),
            PluginSettingsDirectoryPath = _root.CreateSubdirectory("settings").FullName
        };
    }

    public void Dispose()
    {
        TestPlugin.Reset();
        _root.Delete(true);
    }

    private Service Restore()
    {
        File.WriteAllText(Config, """{"Value":"original"}""");
        _settings.TranSvcDatas.Add(new("source", "测试服务", false));
        _manager.RestoreServices(_meta, _settings.TranSvcDatas);
        return Assert.Single(_manager.AllServices);
    }

    [Fact]
    public void RestoreMatchesConfigurationInOrderWithoutConstructingPlugins()
    {
        File.WriteAllText(Config, "{}");
        File.WriteAllText(Path.Combine(_meta.PluginSettingsDirectoryPath, "another.json"), "{}");
        _manager.RestoreServices(_meta,
        [
            new("source", "置顶", false, new() { ExecMode = ExecutionMode.Pinned, AutoBackTranslation = true }),
            new("missing", "文件不存在", true),
            new("another", "自动", true)
        ]);

        var services = _manager.AllServices.ToArray();
        Assert.Equal(["source", "another"], services.Select(s => s.ServiceID));
        Assert.False(services[0].IsEnabled);
        Assert.Equal("置顶", services[0].DisplayName);
        Assert.Equal(ExecutionMode.Pinned, services[0].Options?.ExecMode);
        Assert.True(services[0].Options?.AutoBackTranslation);
        Assert.All(services, service =>
        {
            Assert.True(service.Supports<ITranslatePlugin>());
            Assert.False(service.Supports<ISharedPromptPlugin>());
            Assert.Null(service.InitializedPlugin);
            Assert.False(service.IsInitialized);
        });
        Assert.Empty(_manager.GetPromptUsers("translate"));
        Assert.Equal(0, TestPlugin.Constructed);
    }

    [Fact]
    public async Task ConcurrentReadersSeeOneCompletedRuntime()
    {
        var service = Restore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        TestPlugin.DuringInit = _ =>
        {
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        var context = Task.Run(() => service.Context);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var readers = Enumerable.Range(0, 12).Select(_ => Task.Run(() => service.Plugin)).ToArray();
        try
        {
            Assert.Null(service.InitializedPlugin);
            Assert.False(service.IsInitialized);
            Assert.True(service.Supports<ITranslatePlugin>());
        }
        finally { release.Set(); }

        var instances = await Task.WhenAll(readers);
        Assert.All(instances, plugin => Assert.Same(service.InitializedPlugin, plugin));
        Assert.Same(await context, service.Context);
        Assert.True(service.IsInitialized);
        service.Initialize();
        Assert.Equal(1, TestPlugin.Constructed);
        Assert.Equal(1, TestPlugin.Initializations);
        service.Dispose();
        service.Dispose();
        Assert.Equal(1, TestPlugin.Disposals);
    }

    [Fact]
    public void FailedInitDiscardsPendingSavesAndCanRetry()
    {
        var service = Restore();
        var original = File.ReadAllBytes(Config);
        File.WriteAllText(Config + ".bak", "backup");
        var changes = new List<string?>();
        service.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        TestPlugin.DuringInit = plugin =>
        {
            plugin.Settings.Value = "incomplete";
            plugin.Context.SaveSettingStorage<TestSettings>();
            throw new InvalidOperationException("模拟初始化失败");
        };

        Assert.False(service.TryInitialize());
        Assert.True(service.InitializationFailed);
        Assert.Throws<InvalidOperationException>(() => service.Plugin);
        Assert.Null(service.InitializedPlugin);
        Assert.False(service.IsInitialized);
        Assert.Equal(2, TestPlugin.Disposals);
        Assert.Equal(original, File.ReadAllBytes(Config));
        Assert.Equal("backup", File.ReadAllText(Config + ".bak"));
        Assert.True(service.Supports<ITranslatePlugin>());
        TestPlugin.DuringInit = null;
        Assert.True(service.TryInitialize());
        Assert.False(service.InitializationFailed);
        Assert.Equal("original", Assert.IsType<TestPlugin>(service.Plugin).Settings.Value);
        Assert.Equal(3, TestPlugin.Constructed);
        Assert.Equal([nameof(Service.InitializationFailed), nameof(Service.InitializationFailed), nameof(Service.InitializedPlugin)], changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedInitPreservesIncompatibleSettingsAndBackupUntilSuccessfulRetry(bool saveOnRetry)
    {
        var service = Restore();
        const string original = """{"Value":{"old":"format"}}""";
        const string backup = """{"Value":"recovered"}""";
        File.WriteAllText(Config, original);
        File.WriteAllText(Config + ".bak", backup);
        TestPlugin.DuringInit = plugin =>
        {
            Assert.Equal("recovered", plugin.Settings.Value);
            plugin.Context.SaveSettingStorage<TestSettings>();
            throw new InvalidOperationException("模拟初始化失败");
        };

        Assert.Throws<InvalidOperationException>(service.Initialize);
        Assert.Equal(original, File.ReadAllText(Config));
        Assert.Equal(backup, File.ReadAllText(Config + ".bak"));

        TestPlugin.DuringInit = plugin =>
        {
            Assert.Equal("recovered", plugin.Settings.Value);
            if (!saveOnRetry) return;
            plugin.Settings.Value = "migrated";
            plugin.Context.SaveSettingStorage<TestSettings>();
        };
        service.Initialize();
        if (saveOnRetry)
        {
            Assert.Contains("migrated", File.ReadAllText(Config));
            Assert.Equal(backup, File.ReadAllText(Config + ".bak"));
        }
        else
        {
            Assert.Equal(backup, File.ReadAllText(Config));
            Assert.False(File.Exists(Config + ".bak"));
        }
    }

    [Fact]
    public void ReentrantAccessCannotPublishPartialInstanceOrStartAnotherAttempt()
    {
        var service = Restore();
        TestPlugin.DuringInit = plugin =>
        {
            Assert.False(service.TryInitialize());
            Assert.Null(service.InitializedPlugin);
            plugin.Settings.Value = "migrated";
            plugin.Context.SaveSettingStorage<TestSettings>();
        };
        Assert.NotNull(service.Plugin);
        Assert.Equal(1, TestPlugin.Initializations);
        Assert.Contains("migrated", File.ReadAllText(Config));
    }

    [Fact]
    public void RemoveUninitializedServiceDeletesFilesWithoutCreatingPlugin()
    {
        var service = Restore();
        File.WriteAllText(Config + ".bak", "backup");
        File.WriteAllText(Config + ".tmp", "temp");
        _manager.RemoveService(service, ServiceType.Translation);

        Assert.Empty(_settings.TranSvcDatas);
        Assert.Empty(_manager.AllServices);
        Assert.False(Directory.Exists(_meta.PluginSettingsDirectoryPath));
        Assert.False(service.TryInitialize());
        Assert.Throws<ObjectDisposedException>(() => service.Context);
        Assert.Equal(0, TestPlugin.Constructed);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, ".bak")]
    [InlineData(true, ".bak")]
    [InlineData(false, ".tmp")]
    [InlineData(true, ".tmp")]
    public void FailedRemovalKeepsServiceUsableAndRetryPersistsDeletion(bool initialized, string lockedSuffix)
    {
        var service = Restore();
        var icon = Path.Combine(_root.FullName, "source.png");
        File.WriteAllText(icon, "icon");
        service.IconPath = icon;
        File.WriteAllText(Config + ".bak", "backup");
        File.WriteAllText(Config + ".tmp", "temp");
        _settings.Save();
        var storage = new StorageBase<ServiceSettings>(Path.Combine(_root.FullName, "ServiceSettings.json"));
        if (initialized) service.Initialize();
        var plugin = service.InitializedPlugin;

        using (File.Open(Config + lockedSuffix, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => _manager.RemoveService(service, ServiceType.Translation));

        Assert.Same(service, Assert.Single(_manager.AllServices));
        Assert.Equal(service.ServiceID, Assert.Single(storage.Load().TranSvcDatas).SvcID);
        Assert.True(File.Exists(icon));
        Assert.Equal("""{"Value":"original"}""", File.ReadAllText(Config));
        Assert.Equal("backup", File.ReadAllText(Config + ".bak"));
        Assert.Same(plugin, service.InitializedPlugin);
        Assert.Equal(0, TestPlugin.Disposals);
        if (initialized) Assert.True(service.TryInitialize());

        _manager.RemoveService(service, ServiceType.Translation);
        Assert.Empty(_manager.AllServices);
        Assert.Empty(_settings.TranSvcDatas);
        var restored = storage.Load();
        Assert.Empty(restored.TranSvcDatas);
        Assert.False(Directory.Exists(_meta.PluginSettingsDirectoryPath));
        Assert.False(File.Exists(icon));
        Assert.False(service.TryInitialize());
        Assert.Equal(initialized ? 1 : 0, TestPlugin.Constructed);
        Assert.Equal(TestPlugin.Constructed, TestPlugin.Disposals);
    }

    [Fact]
    public void RemovalDuringInitCannotRecreateDeletedService()
    {
        var service = Restore();
        TestPlugin.DuringInit = plugin =>
        {
            plugin.Context.SaveSettingStorage<TestSettings>();
            _manager.RemoveService(service, ServiceType.Translation);
        };
        Assert.False(service.TryInitialize());
        Assert.Null(service.InitializedPlugin);
        Assert.False(File.Exists(Config));
        Assert.Empty(_manager.AllServices);
        Assert.Equal(1, TestPlugin.Disposals);
    }

    [Theory]
    [InlineData("{", "recovered")]
    [InlineData("{\"Value\":{}}", "recovered")]
    [InlineData("{\"Value\":\"current\"}", "current")]
    public void DuplicateUsesTheSameTypedRecoveryAsFirstUseWithoutInitializingTheSource(
        string primary, string expected)
    {
        var service = Restore();
        const string backup = """{"Value":"recovered"}""";
        File.WriteAllText(Config, primary);
        File.WriteAllText(Config + ".bak", backup);

        var copy = Assert.IsType<Service>(_manager.DuplicateService(service, ServiceType.Translation));
        Assert.Equal(expected, Assert.IsType<TestPlugin>(copy.Plugin).Settings.Value);
        Assert.Null(service.InitializedPlugin);
        Assert.Equal(1, TestPlugin.Constructed);
        var copyPath = Path.Combine(_meta.PluginSettingsDirectoryPath, copy.ServiceID + ".json");
        Assert.Equal(expected == "current" ? primary : backup, File.ReadAllText(copyPath));
        Assert.Equal(primary, File.ReadAllText(Config));
        Assert.Equal(backup, File.ReadAllText(Config + ".bak"));
        Assert.Equal(expected, Assert.IsType<TestPlugin>(service.Plugin).Settings.Value);
    }

    [Fact]
    public void FailedDuplicateRecoveryLeavesOnlyTheOriginalFiles()
    {
        var service = Restore();
        File.Copy(Config, Config + ".bak");
        File.WriteAllText(Config, "{");
        TestPlugin.DuringInit = _ => throw new InvalidOperationException();

        Assert.Null(_manager.DuplicateService(service, ServiceType.Translation));
        Assert.Null(service.InitializedPlugin);
        Assert.Equal([Config, Config + ".bak"], Directory.GetFiles(_meta.PluginSettingsDirectoryPath).Order());
        Assert.Equal("{", File.ReadAllText(Config));
        Assert.Equal("""{"Value":"original"}""", File.ReadAllText(Config + ".bak"));
    }

    [Fact]
    public void DuplicateFailureCleansOnlyCopyAndDoesNotRetryDuringRollback()
    {
        var service = Restore();
        TestPlugin.DuringInit = _ => throw new InvalidOperationException();
        Assert.Null(_manager.DuplicateService(service, ServiceType.Translation));
        Assert.Equal(1, TestPlugin.Initializations);
        Assert.Equal(1, TestPlugin.Disposals);
        Assert.Null(service.InitializedPlugin);
        Assert.Same(service, Assert.Single(_manager.AllServices));
        Assert.Equal(Config, Assert.Single(Directory.EnumerateFiles(_meta.PluginSettingsDirectoryPath)));
        TestPlugin.DuringInit = null;
        var copy = Assert.IsType<Service>(_manager.DuplicateService(service, ServiceType.Translation));
        Assert.Null(service.InitializedPlugin);
        Assert.Equal("original", Assert.IsType<TestPlugin>(copy.Plugin).Settings.Value);
    }

    [Fact]
    public void ExplicitPromptSelectionIsReportedWithoutLoadingTheService()
    {
        _meta.PluginType = typeof(OpenAI);
        var service = Restore();
        var prompt = _library.GetTemplates(PromptKind.Text).First();
        _library.SaveTemplate(prompt, service.ServiceID);

        Assert.Equal([service.DisplayName], _manager.GetPromptUsers(prompt.Id));
        Assert.Null(service.InitializedPlugin);
    }

    [Fact]
    public void DuplicateBeforeFirstUseMigratesLegacyBackupOnlyOnce()
    {
        _meta.PluginType = typeof(OpenAI);
        var service = Restore();
        File.WriteAllText(Config + ".bak",
            """{"Prompts":[{"Name":"旧模板","Items":[{"role":"user","content":"text"}],"IsEnabled":true}]}""");
        var count = _library.GetTemplates().Count;
        var copy = Assert.IsType<Service>(_manager.DuplicateService(service, ServiceType.Translation));
        Assert.True(_library.HasMigratedLegacyPrompts(service.ServiceID));
        Assert.True(_library.HasMigratedLegacyPrompts(copy.ServiceID));
        Assert.Equal(count + 1, _library.GetTemplates().Count);
        var selected = _library.GetSelected(service.ServiceID, PromptKind.Text);
        Assert.Equal([service.DisplayName, copy.DisplayName], _manager.GetPromptUsers(selected.Id));
    }

    [Fact]
    public void RestoreAfterUpgradeUsesNewMetadataAndKeepsExistingSettings()
    {
        _meta.Version = "1";
        _meta.PluginType = typeof(OpenAI);
        var previous = Restore();
        _meta.Version = "2";
        _meta.PluginType = typeof(TestPlugin);
        var restarted = new ServiceManager(null!, _settings, NullLogger<ServiceManager>.Instance, _library);
        restarted.RestoreServices(_meta, _settings.TranSvcDatas);
        var current = Assert.Single(restarted.AllServices);

        Assert.Equal(previous.ServiceID, current.ServiceID);
        Assert.Equal("1", previous.MetaData.Version);
        Assert.True(previous.Supports<ISharedPromptPlugin>());
        Assert.Null(previous.InitializedPlugin);
        Assert.Equal("2", current.MetaData.Version);
        Assert.False(current.Supports<ISharedPromptPlugin>());
        Assert.Null(current.InitializedPlugin);
        Assert.Equal("original", Assert.IsType<TestPlugin>(current.Plugin).Settings.Value);
    }

    [Fact]
    public void InjectedPluginRemainsUsableWithoutCallingInit()
    {
        using var service = new Service { Plugin = new TestPlugin() };
        Assert.True(service.TryInitialize());
        Assert.True(service.Supports<ITranslatePlugin>());
        Assert.Same(service.Plugin, service.InitializedPlugin);
        Assert.Equal(0, TestPlugin.Initializations);
    }

    private sealed class TestStorage : AppStorage<ServiceSettings>
    {
        internal TestStorage(DirectoryInfo root, ServiceSettings settings)
        {
            DirectoryPath = root.FullName;
            FilePath = Path.Combine(DirectoryPath, "ServiceSettings.json");
            Data = settings;
        }
    }

    private sealed class TestSettings
    {
        public string Value { get; set; } = "";
    }

    private sealed class TestPlugin : TranslatePluginBase
    {
        internal static int Constructed, Initializations, Disposals;
        internal static Action<TestPlugin>? DuringInit;
        internal IPluginContext Context { get; private set; } = null!;
        internal TestSettings Settings { get; private set; } = null!;

        public TestPlugin() => Interlocked.Increment(ref Constructed);

        internal static void Reset()
        {
            Constructed = Initializations = Disposals = 0;
            DuringInit = null;
        }

        public override void Init(IPluginContext context)
        {
            Interlocked.Increment(ref Initializations);
            Context = context;
            Settings = context.LoadSettingStorage<TestSettings>();
            DuringInit?.Invoke(this);
        }

        public override void Dispose() => Interlocked.Increment(ref Disposals);
        public override Control GetSettingUI() => throw new NotSupportedException();
        public override string? GetSourceLanguage(LangEnum langEnum) => null;
        public override string? GetTargetLanguage(LangEnum langEnum) => null;
        public override Task TranslateAsync(TranslateRequest request, TranslateResult result,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
