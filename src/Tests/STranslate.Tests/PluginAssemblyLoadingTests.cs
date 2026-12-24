using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Text.Json;
using OcrSpace = STranslate.Plugin.Ocr.OcrSpace.Main;
using OpenAI = STranslate.Plugin.Translate.OpenAI.Main;

namespace STranslate.Tests;

public class PluginAssemblyLoadingTests
{
    private static PluginMetaData Read(string json, bool preinstalled = true)
    {
        var metadata = JsonSerializer.Deserialize<PluginMetaData>(json)!;
        metadata.IsPrePlugin = preinstalled;
        return metadata;
    }

    [Fact]
    public async Task ClonesShareOneResolutionAndServiceFiltersDoNotLoadTheAssembly()
    {
        var metadata = Read("""{"PluginInterfaces":["ITranslatePlugin","ISharedPromptPlugin"]}""");
        var loads = 0;
        Assert.True(metadata.TryDeferPluginType(() =>
        {
            Interlocked.Increment(ref loads);
            return typeof(OpenAI);
        }));

        using var service = new Service { MetaData = metadata.Clone() };
        Assert.True(service.Supports<IPlugin>());
        Assert.True(service.Supports<ITranslatePlugin>());
        Assert.True(service.Supports<ISharedPromptPlugin>());
        Assert.False(service.Supports<ILlm>());
        Assert.False(service.Supports<IOcrPlugin>());
        Assert.False(service.Supports<IDictionaryPlugin>());
        Assert.False(service.Supports<ITtsPlugin>());
        Assert.False(service.Supports<IVocabularyPlugin>());
        Assert.Equal(0, loads);

        var clones = Enumerable.Range(0, 12).Select(_ => metadata.Clone()).ToArray();
        var types = await Task.WhenAll(clones.Select(clone => Task.Run(() => clone.PluginType)));
        Assert.All(types, type => Assert.Same(typeof(OpenAI), type));
        Assert.Same(typeof(OpenAI), metadata.PluginType);
        Assert.Same(typeof(OpenAI), service.MetaData.PluginType);
        Assert.True(metadata.Supports<TranslatePluginBase>());
        Assert.Equal(1, loads);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"PluginInterfaces":"IOcrPlugin"}""")]
    [InlineData("""{"PluginInterfaces":[]}""")]
    [InlineData("""{"PluginInterfaces":["ILlm"]}""")]
    [InlineData("""{"PluginInterfaces":["IOcrPlugin",null]}""")]
    [InlineData("""{"PluginInterfaces":["IOcrPlugin","IOcrPlugin"]}""")]
    [InlineData("""{"PluginInterfaces":["IOcrPlugin","IUnknown"]}""")]
    public void MissingOrMalformedDeclarationsRequestReflection(string json)
    {
        var metadata = Read(json);
        Assert.False(metadata.TryDeferPluginType(() => throw new InvalidOperationException()));
        Assert.Null(metadata.PluginType);
    }

    [Fact]
    public void RetryFromAnotherCloneAfterLoadFailureOrInterfaceMismatch()
    {
        var metadata = Read("""{"PluginInterfaces":["IOcrPlugin"]}""");
        var loads = 0;
        Assert.True(metadata.TryDeferPluginType(() => (++loads) switch
        {
            1 => throw new FileNotFoundException(),
            2 => typeof(OpenAI),
            _ => typeof(OcrSpace)
        }));
        var clone = metadata.Clone();
        Assert.Throws<FileNotFoundException>(() => clone.PluginType);
        Assert.Throws<InvalidDataException>(() => metadata.CreatePluginService());
        Assert.True(clone.Supports<IOcrPlugin>());
        Assert.Equal(2, loads);
        using var plugin = clone.CreatePluginService();
        Assert.IsType<OcrSpace>(plugin);
        Assert.Same(typeof(OcrSpace), metadata.PluginType);
        Assert.Equal(3, loads);
    }

    [Fact]
    public void UserPluginIgnoresEvenWellFormedDeclarations()
    {
        var metadata = Read("""{"PluginInterfaces":["ITranslatePlugin"]}""", preinstalled: false);
        Assert.False(metadata.TryDeferPluginType(() => throw new InvalidOperationException()));
    }

    [Fact]
    public void DiscoveryReadsAssemblyIdentityWithoutLoadingASecondCopy()
    {
        // WPF 按程序集名查找 XAML 资源。真实的跨上下文激活由独立的 MemoryBaseline 子进程验证。
        var metadata = Read("""{"PluginInterfaces":["IOcrPlugin"]}""");
        var assembly = typeof(OcrSpace).Assembly;
        int Copies() => AppDomain.CurrentDomain.GetAssemblies().Count(a => a.FullName == assembly.FullName);
        var before = Copies();
        metadata.PluginID = "ocr";
        metadata.ExecuteFileName = Path.GetFileName(assembly.Location);
        metadata.PluginDirectory = Path.GetDirectoryName(assembly.Location)!;
        var result = PluginManager.LoadPluginPairFromMetaData(metadata);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(assembly.GetName().Name, metadata.AssemblyName);
        Assert.Equal(metadata.AssemblyName, Path.GetFileName(metadata.PluginSettingsDirectoryPath));
        Assert.Equal(metadata.AssemblyName, Path.GetFileName(metadata.PluginCacheDirectoryPath));
        Assert.True(metadata.Supports<IOcrPlugin>());
        Assert.False(metadata.Supports<ITranslatePlugin>());

        Assert.Equal(before, Copies());
    }

    [Fact]
    public void InstallRejectsAnAssemblyWithoutAnEntryPointEvenWithValidDeclarations()
    {
        // 选用不含 WPF 资源的程序集，避免影响同一测试进程的界面资源解析。
        var metadata = Read("""{"PluginInterfaces":["ITranslatePlugin"]}""");
        var path = typeof(FactAttribute).Assembly.Location;
        metadata.ExecuteFileName = Path.GetFileName(path);
        metadata.PluginDirectory = Path.GetDirectoryName(path)!;
        var result = PluginManager.LoadPluginPairFromMetaData(metadata, allowDeferred: false);
        Assert.False(result.IsSuccess);
        Assert.IsType<TypeLoadException>(result.Exception);
    }

    [Fact]
    public void DuplicateSelectionUsesVersionBeforeLoadingEitherAssembly()
    {
        var older = Read("""{"PluginID":"a","Version":"1.9","PluginInterfaces":["IOcrPlugin"]}""");
        var newer = Read("""{"PluginID":"a","Version":"1.10"}""", preinstalled: false);
        var other = Read("""{"PluginID":"b","Version":"1.0"}""");
        Assert.True(older.TryDeferPluginType(() => throw new InvalidOperationException()));

        var (selected, skipped) = PluginManager.GetUniqueLatestPluginMeta([older, other, newer]);
        Assert.Equal([newer, other], selected);
        Assert.Same(older, Assert.Single(skipped));
    }
}
