using STranslate.Core;
using STranslate.Plugin;
using STranslate.ViewModels;
using System.IO;
using System.Reflection;
using System.Text.Json;
using OpenAI = STranslate.Plugin.Translate.OpenAI.Main;
using BigModel = STranslate.Plugin.Translate.BigModel.Main;
using OpenAIOcr = STranslate.Plugin.Ocr.OpenAI.Main;

namespace STranslate.Tests;

public class SharedPromptTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("STranslate_PromptTests_");
    private string PathToLibrary => Path.Combine(_directory.FullName, "PromptLibrary.json");

    [Fact]
    public async Task TransferRoundTripsBothKindsAndPreservesLocalReferences()
    {
        var source = new PromptLibrary(PathToLibrary);
        source.SaveTemplate(new("tech", "技术", PromptKind.Text, [new("system", "rules"), new("user", "$content")]), "source-service");
        source.SaveTemplate(new("ocr", "公式", PromptKind.Ocr, [new("user", "OCR $target")]));
        var file = Path.Combine(_directory.FullName, "export.json");
        await source.ExportAsync(file);
        Assert.DoesNotContain("source-service", await File.ReadAllTextAsync(file));
        var target = new PromptLibrary(Path.Combine(_directory.FullName, "target.json"));
        using var selection = new ServicePromptSelection(target, "local", PromptKind.Text);
        target.SaveTemplate(new("existing", "技术", PromptKind.Text, [new("user", "local")]), "local");
        Assert.Equal(2, await target.ImportAsync(file));
        Assert.Equal("existing", selection.SelectedPromptId);
        Assert.Equal(source.GetSelected("source-service", PromptKind.Text).Messages.ToArray(),
            selection.Prompts.Single(p => p.Name == "技术 (2)").Messages.ToArray());
        Assert.Contains(target.GetTemplates(PromptKind.Ocr), p => p.Name == "公式");
        Assert.Equal(0, await target.ImportAsync(file));
    }

    [Fact]
    public async Task SelectedTransferUsesPreviewedTemplatesAndMergesOnlyChosenRows()
    {
        var source = new PromptLibrary(PathToLibrary);
        source.SaveTemplate(new("text", "同名", PromptKind.Text, [new("user", "翻译")]), "source-service");
        source.SaveTemplate(new("skip", "跳过", PromptKind.Ocr, [new("user", "跳过")]));
        source.SaveTemplate(new("ocr", "同名", PromptKind.Ocr, [new("user", "识别")]));
        var selected = source.GetExportTemplates().Where(p => p.Name == "同名").ToArray();
        source.SaveTemplate(new("text", "已改名", PromptKind.Text, [new("user", "新的正文")]));

        var file = Path.Combine(_directory.FullName, "selection.json");
        await source.ExportAsync(file, selected);
        var candidates = await PromptLibrary.ReadImportAsync(file);
        Assert.Equal([PromptKind.Text, PromptKind.Ocr], candidates.Select(p => p.Kind));
        Assert.All(candidates, p => Assert.Equal("同名", p.Name));
        Assert.Equal("翻译", Assert.Single(candidates[0].Messages).Content);

        File.Delete(file);
        var target = new PromptLibrary(Path.Combine(_directory.FullName, "target.json"));
        var originalId = target.GetSelected("local", PromptKind.Ocr).Id;
        Assert.Equal(1, target.ImportTemplates([candidates[1]]));
        Assert.Equal(0, target.ImportTemplates([candidates[1]]));
        Assert.Equal("识别", target.GetTemplates(PromptKind.Ocr).Single(p => p.Name == "同名").Messages[0].Content);
        Assert.DoesNotContain(target.GetTemplates(PromptKind.Text), p => p.Name == "同名");
        Assert.Equal(originalId, target.GetSelected("local", PromptKind.Ocr).Id);
    }

    [Fact]
    public async Task EmptyTransferSelectionLeavesBothFilesUntouched()
    {
        var library = new PromptLibrary(PathToLibrary);
        var file = Path.Combine(_directory.FullName, "existing.json");
        await File.WriteAllTextAsync(file, "已有内容");

        await library.ExportAsync(file, []);
        Assert.Equal("已有内容", await File.ReadAllTextAsync(file));
        Assert.Equal(0, library.ImportTemplates([]));
        Assert.False(File.Exists(PathToLibrary));
    }

    [Fact]
    public async Task InvalidImportDoesNotPartiallySave()
    {
        var library = new PromptLibrary(PathToLibrary);
        var file = Path.Combine(_directory.FullName, "invalid.json");
        await File.WriteAllTextAsync(file, """
            {"version":1,"templates":[{"name":"one","kind":"text","messages":[{"role":"user","content":"x"}]},
              {"name":"two","kind":"ocr","messages":[{"role":"unknown","content":"x"}]}]}
            """);
        await Assert.ThrowsAsync<InvalidDataException>(() => library.ImportAsync(file));
        Assert.DoesNotContain(library.GetTemplates(PromptKind.Text), p => p.Name == "one");
        Assert.False(File.Exists(PathToLibrary));
    }
    public void Dispose() => _directory.Delete(true);

    [Theory]
    [InlineData(PromptKind.Text)]
    [InlineData(PromptKind.Ocr)]
    public void DeletingReferencedDefaultsKeepsServicesUsableAfterReload(PromptKind kind)
    {
        var library = new PromptLibrary(PathToLibrary);
        var original = library.GetSelected("implicit", kind);
        var other = library.GetTemplates(kind).First(p => p.Id != original.Id);
        library.Select("explicit", kind, other.Id);
        library.Select("explicit", kind, original.Id);
        library.Select("unaffected", kind, other.Id);
        foreach (var prompt in library.GetTemplates(kind).Where(p => p.Id != original.Id && p.Id != other.Id))
            library.Delete(prompt);

        library.Delete(original);
        var restored = new PromptLibrary(PathToLibrary);
        foreach (var service in new[] { "implicit", "explicit", "unaffected" })
            Assert.Equal(other.Id, restored.GetSelected(service, kind).Id);
        Assert.Equal(other.Id, Assert.Single(restored.GetTemplates(kind)).Id);

        var expected = Assert.Single(restored.GetReplacementDefaults(new HashSet<string> { other.Id })).Prompt;
        restored.Delete(other);
        var reopened = new PromptLibrary(PathToLibrary);
        Assert.NotEqual(other.Id, expected.Id);
        Assert.Equal(expected.Id, Assert.Single(reopened.GetTemplates(kind)).Id);
        Assert.Equal(expected.Id, reopened.GetSelected("explicit", kind).Id);
        Assert.Equal(expected.Id, reopened.GetSelected("unaffected", kind).Id);
    }

    [Fact]
    public void BatchDeleteAcrossKindsSavesOnceAndOnlyReassignsAffectedServices()
    {
        var library = new PromptLibrary(PathToLibrary);
        var text = library.GetTemplates(PromptKind.Text);
        var ocr = library.GetTemplates(PromptKind.Ocr);
        var remove = new SharedPrompt("remove", "同名", PromptKind.Text, [new("user", "翻译")]);
        var keep = new SharedPrompt("keep", "同名", PromptKind.Ocr, [new("user", "识别")]);
        library.SaveTemplate(remove, "changed");
        library.SaveTemplate(keep, "unchanged");
        using var changed = new ServicePromptSelection(library, "changed", PromptKind.Text);
        using var unchanged = new ServicePromptSelection(library, "unchanged", PromptKind.Ocr);
        SharedPrompt[] selected = [text[0], text[1], remove, ocr[0]];
        var ids = selected.Select(p => p.Id).ToHashSet();
        var preview = library.GetReplacementDefaults(ids).ToArray();
        Assert.All(preview, replacement => Assert.False(replacement.RestoreBuiltIn));
        Assert.Equal([text[2].Id, ocr[1].Id], preview.Select(r => r.Prompt.Id));

        var before = File.ReadAllText(PathToLibrary);
        var notifications = new List<PromptKind?>();
        library.Changed += (kind, _) => notifications.Add(kind);
        library.Delete(selected);
        library.Delete(selected);
        Assert.Null(Assert.Single(notifications));
        Assert.Equal(before, File.ReadAllText(PathToLibrary + ".bak"));
        Assert.Equal(text[2].Id, changed.SelectedPromptId);
        Assert.Equal(keep.Id, unchanged.SelectedPromptId);
        Assert.DoesNotContain(changed.Options, p => ids.Contains(p.Id));
        Assert.DoesNotContain(unchanged.Options, p => ids.Contains(p.Id));

        var reopened = new PromptLibrary(PathToLibrary);
        Assert.DoesNotContain(reopened.GetTemplates(), p => ids.Contains(p.Id));
        Assert.Equal(text[2].Id, reopened.GetSelected("changed", PromptKind.Text).Id);
        Assert.Equal(ocr[1].Id, reopened.GetSelected("implicit", PromptKind.Ocr).Id);
        Assert.Equal(keep.Id, reopened.GetSelected("unchanged", PromptKind.Ocr).Id);
    }

    [Fact]
    public void SelectingTheWholeLibraryRestoresOnePristineBuiltInPerKind()
    {
        var library = new PromptLibrary(PathToLibrary);
        foreach (var kind in Enum.GetValues<PromptKind>())
        {
            var id = PromptDefaults.DefaultId(kind);
            library.SaveTemplate(new(id, "已自定义", kind, [new("user", "已修改")]), kind.ToString());
        }
        var selected = library.GetTemplates();
        var preview = library.GetReplacementDefaults(selected.Select(p => p.Id).ToHashSet()).ToArray();
        Assert.Equal(2, preview.Length);
        Assert.All(preview, r => Assert.True(r.RestoreBuiltIn));
        library.Delete(selected);

        var reopened = new PromptLibrary(PathToLibrary);
        foreach (var (expected, _) in preview)
        {
            var prompt = Assert.Single(reopened.GetTemplates(expected.Kind));
            Assert.Equal(expected.Id, prompt.Id);
            Assert.Equal(expected.Name, prompt.Name);
            Assert.Equal(expected.Messages.ToArray(), prompt.Messages.ToArray());
            Assert.Equal(prompt.Id, reopened.GetSelected(expected.Kind.ToString(), expected.Kind).Id);
        }
    }

    [Fact]
    public void RoleMappingPreservesExamplesAndSystemInstructions()
    {
        var template = new SharedPrompt("roles", "示例", PromptKind.Text, [
            new("system", "Translate to $target"), new("system", "Keep names"),
            new("user", "example"), new("assistant", "示例"), new("user", "$content")]);
        var separate = template.Render("en", "zh", "input", SystemPromptPlacement.Separate, "model");
        Assert.Equal("Translate to zh\n\nKeep names", separate.SystemInstruction);
        Assert.Equal(["user", "model", "user"], separate.Messages.Select(m => m.Role));
        var inline = template.Render("en", "zh", "input", SystemPromptPlacement.FirstUser, "model");
        Assert.Null(inline.SystemInstruction);
        Assert.Equal("Translate to zh\n\nKeep names\n\nexample", inline.Messages[0].Content);
        Assert.Equal("input", inline.Messages[^1].Content);
        Assert.Equal(["system", "system", "user", "assistant", "user"], template.Render("en", "zh", "input").Select(m => m.Role));
        var interleaved = new SharedPrompt("mixed", "示例", PromptKind.Text, [new("user", "a"), new("system", "b")]);
        Assert.Throws<NotSupportedException>(() => interleaved.Render(null, "zh", "x", SystemPromptPlacement.Separate));
    }

    [Fact]
    public void CatalogSharesEditsAndPersistsIndependentServiceSelections()
    {
        var library = new PromptLibrary(PathToLibrary);
        using var first = new ServicePromptSelection(library, "openai-1", PromptKind.Text);
        using var second = new ServicePromptSelection(library, "openai-2", PromptKind.Text);
        using var ocr = new ServicePromptSelection(library, "ocr", PromptKind.Ocr);
        var original = new SharedPrompt("technical", "技术翻译", PromptKind.Text, [new("user", "$content")]);
        library.SaveTemplate(original);
        Assert.Contains(original, first.Prompts);
        Assert.Contains(original, second.Prompts);
        Assert.DoesNotContain(original, ocr.Prompts);
        Assert.Equal("Md & Latex", ocr.SelectedPrompt.Name);
        first.SelectedPromptId = second.SelectedPromptId = original.Id;
        ocr.SelectedPromptId = original.Id;
        Assert.Equal(PromptKind.Ocr, ocr.SelectedPrompt.Kind);

        var revised = new SharedPrompt(original.Id, "技术文档", PromptKind.Text, [new("user", "保留代码：$content")]);
        library.SaveTemplate(revised);
        Assert.Same(revised, first.SelectedPrompt);
        Assert.Same(revised, second.SelectedPrompt);
        library.Move(revised, -1);
        var variant = new SharedPrompt("variant", "技术文档（精简）", PromptKind.Text, [new("user", "精简：$content")]);
        library.SaveTemplate(variant, "openai-1");
        Assert.Same(variant, first.SelectedPrompt);
        Assert.Same(revised, second.SelectedPrompt);
        Assert.Contains(variant, second.Prompts);

        var restored = new PromptLibrary(PathToLibrary);
        Assert.Equal(variant.Id, restored.GetSelected("openai-1", PromptKind.Text).Id);
        Assert.Equal(revised.Id, restored.GetSelected("openai-2", PromptKind.Text).Id);
        Assert.Equal(first.Prompts.Select(p => p.Id), restored.GetTemplates(PromptKind.Text).Select(p => p.Id));
        restored.Delete(restored.GetSelected("openai-2", PromptKind.Text));
        var reloaded = new PromptLibrary(PathToLibrary);
        Assert.Equal("翻译", reloaded.GetSelected("openai-2", PromptKind.Text).Name);
        Assert.Equal(variant.Id, reloaded.GetSelected("openai-1", PromptKind.Text).Id);
    }

    [Fact]
    public async Task BothTranslationProvidersSendTheCapturedMessagesAndCacheMatchesTheContent()
    {
        var library = new PromptLibrary(PathToLibrary);
        using var a = new ServicePromptSelection(library, "a", PromptKind.Text);
        using var b = new ServicePromptSelection(library, "b", PromptKind.Text);
        using var openAI = new OpenAI { PromptSelection = a };
        using var bigModel = new BigModel { PromptSelection = b };
        var bodies = new List<JsonElement>();
        openAI.Init(CreateContext(bodies));
        bigModel.Init(CreateContext(bodies));
        var prompt = new SharedPrompt("tech", "技术翻译", PromptKind.Text, [new("user", "v1 $content")]);
        library.SaveTemplate(prompt);
        a.SelectedPromptId = b.SelectedPromptId = prompt.Id;
        var flow = new TranslationResultCoordinator(key => key);
        var old = flow.BeginAutomaticOperation("input", LangEnum.English, LangEnum.ChineseSimplified, default);
        old.TryPrepare(openAI);
        old.TryPrepare(bigModel);
        var revised = new SharedPrompt(prompt.Id, prompt.Name, PromptKind.Text, [new("user", "v2 $content")]);
        library.SaveTemplate(revised);
        foreach (var plugin in new ITranslatePlugin[] { openAI, bigModel })
        {
            var result = await old.TranslateAsync(plugin, old.SourceLang, old.TargetLang);
            Assert.True(result.IsSuccess, result.Text);
        }
        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, body => Assert.Equal("v1 input", body.GetProperty("messages")[0].GetProperty("content").GetString()));
        var bound = flow.GetResultContext(openAI.TransResult)!;
        var back = flow.BeginBackOperation(bound, default);
        back.TryPrepareBack(openAI);
        await back.BackTranslateAsync(openAI, "translated", old.TargetLang, old.SourceLang);
        Assert.Equal("v1 translated", bodies[^1].GetProperty("messages")[0].GetProperty("content").GetString());

        var current = flow.BeginAutomaticOperation("input", old.SourceLang, old.TargetLang, default);
        current.TryPrepare(openAI);
        current.TryPrepare(bigModel);
        var service = new Service { ServiceID = "a", MetaData = new() { PluginID = "openai" }, Plugin = openAI };
        var history = new HistoryModel { SourceText = "input", Data = [new(service)
            { TransResult = new() { Text = "old output" }, PromptFingerprint = prompt.Fingerprint }] };
        Assert.Single(MainWindowViewModel.PopulateResultsFromCache(history, [service], current));
        foreach (var plugin in new ITranslatePlugin[] { openAI, bigModel })
            await current.TranslateAsync(plugin, current.SourceLang, current.TargetLang);
        Assert.All(bodies.TakeLast(2), body => Assert.Equal("v2 input", body.GetProperty("messages")[0].GetProperty("content").GetString()));
        Assert.Equal(revised.Fingerprint, new SharedPrompt(revised.Id, "改名", revised.Kind, revised.Messages).Fingerprint);
    }

    [Fact]
    public async Task OcrUsesOnlyImageTemplatesAndSendsTheImageWithTheSnapshot()
    {
        var library = new PromptLibrary(PathToLibrary);
        using var selection = new ServicePromptSelection(library, "ocr", PromptKind.Ocr);
        using var plugin = new OpenAIOcr { PromptSelection = selection };
        var bodies = new List<JsonElement>();
        plugin.Init(CreateContext(bodies));
        var template = new SharedPrompt("image", "录入", PromptKind.Ocr, [new("user", "OCR $target")]);
        library.SaveTemplate(template, "ocr");
        var request = new OcrRequest([1, 2, 3], LangEnum.English) { Prompt = selection.SelectedPrompt };
        selection.SelectedPromptId = "ocr-markdown";
        var result = await plugin.RecognizeAsync(request, default);
        Assert.Equal("ok", result.Text);
        Assert.All(selection.Prompts, p => Assert.Equal(PromptKind.Ocr, p.Kind));
        var content = Assert.Single(bodies).GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("OCR English", content[0].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64,AQID", content[1].GetProperty("image_url").GetProperty("url").GetString());
        var example = new SharedPrompt("example", "示例", PromptKind.Ocr,
            [new("system", "OCR"), new("user", "Example"), new("assistant", "Example output")]);
        await plugin.RecognizeAsync(request with { Prompt = example }, default);
        var sent = bodies[^1].GetProperty("messages");
        Assert.Equal("assistant", sent[2].GetProperty("role").GetString());
        Assert.Equal("Example output", sent[2].GetProperty("content").GetString());
        Assert.Equal("user", sent[3].GetProperty("role").GetString());
        Assert.Equal("image_url", sent[3].GetProperty("content")[0].GetProperty("type").GetString());
    }

    internal static IPluginContext CreateContext(List<JsonElement> bodies, IPluginContext? settingsContext = null)
    {
        var http = DispatchProxy.Create<IHttpService, OpenAIModelDiscoveryTests.ServiceProxy>();
        ((OpenAIModelDiscoveryTests.ServiceProxy)(object)http).Handler = (method, args) =>
        {
            bodies.Add(JsonSerializer.SerializeToElement(args[1]));
            switch (method.Name)
            {
                case nameof(IHttpService.StreamPostAsyncEnumerable): return StreamResponse();
                case nameof(IHttpService.StreamPostAsync):
                    ((Action<string>)args[2]!)("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}");
                    return Task.CompletedTask;
                case nameof(IHttpService.PostAsync): return Task.FromResult("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
                default: throw new NotSupportedException(method.Name);
            }
        };
        var context = DispatchProxy.Create<IPluginContext, OpenAIModelDiscoveryTests.ServiceProxy>();
        ((OpenAIModelDiscoveryTests.ServiceProxy)(object)context).Handler = (method, args) => method.Name switch
        {
            "get_HttpService" => http,
            "get_ImageQuality" => ImageQuality.Medium,
            nameof(IPluginContext.GetTranslation) => args[0],
            nameof(IPluginContext.LoadSettingStorage) when settingsContext != null => method.Invoke(settingsContext, args),
            nameof(IPluginContext.LoadSettingStorage) => Activator.CreateInstance(method.GetGenericArguments()[0]),
            _ => throw new NotSupportedException(method.Name)
        };
        return context;
    }

    private static async IAsyncEnumerable<string> StreamResponse()
    {
        await Task.CompletedTask;
        yield return "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}";
    }
}
