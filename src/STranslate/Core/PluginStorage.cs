using STranslate.Plugin;
using System.IO;
using System.Text.Json;

namespace STranslate.Core;

public class PluginStorage<T> : StorageBase<T>, IPluginSavable where T : new()
{
    private bool _retryLegacyBackupRead;

    public PluginStorage(PluginMetaData metaData, string serviceId)
    {
        DirectoryPath = metaData.PluginSettingsDirectoryPath;
        // 插件配置目录如果未配置可以不创建
        //EnsureDirectoryExists();

        FilePath = Path.Combine(DirectoryPath, $"{serviceId}{FileSuffix}");
    }

    internal void MigrateLegacyPrompts(ServicePromptSelection selection, LegacyPromptSettings settings)
    {
        if (!selection.HasMigratedLegacyPrompts)
        {
            var fromBackup = LoadedFromBackup || settings.LegacyPrompts is null;
            if (settings.LegacyPrompts is null)
                ReadLegacyPromptBackup(settings);
            if (settings.LegacyPrompts is not { } json) return;
            var prompts = json.Deserialize<List<Prompt>>() ?? throw new JsonException("旧提示词列表为空值。");
            selection.MigrateLegacyPrompts(prompts, fromBackup ? "配置备份 (.bak)" : "主配置");
        }
        // 旧字段在下一次正常保存设置时清理，库写入失败时仍保留原始 JSON。
        settings.LegacyPrompts = null;
    }

    private void ReadLegacyPromptBackup(LegacyPromptSettings settings)
    {
        // 读取失败时，下次保存前须先取回唯一可能留在 .bak 里的提示词。
        _retryLegacyBackupRead = true;
        try
        {
            using var stream = File.OpenRead(BackupFilePath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("Prompts", out var prompts) && prompts.ValueKind != JsonValueKind.Null)
                settings.LegacyPrompts = prompts.Clone();
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException)
        {
            // 无效的备份没有可还原的配置，继续使用当前主文件。
        }
        _retryLegacyBackupRead = false;
    }

    public override void Save()
    {
        try
        {
            if (_retryLegacyBackupRead && Data is LegacyPromptSettings settings)
                ReadLegacyPromptBackup(settings);
            base.Save();
        }
        catch (Exception e)
        {
            Console.WriteLine($"Failed to save ST settings to path: {FilePath}", e);
        }
    }

    public override async Task SaveAsync()
    {
        try
        {
            if (_retryLegacyBackupRead && Data is LegacyPromptSettings settings)
                ReadLegacyPromptBackup(settings);
            await base.SaveAsync();
        }
        catch (Exception e)
        {
            Console.WriteLine($"Failed to save ST settings to path: {FilePath}", e);
        }
    }

    /// <summary>
    /// 尝试删除未使用的插件设置目录
    /// </summary>
    public void Clean()
    {
        if (!Directory.Exists(DirectoryPath))
            return;

        if (Directory.EnumerateFileSystemEntries(DirectoryPath).Any())
            return;
        try
        {
            Directory.Delete(DirectoryPath);
        }
        catch (Exception e)
        {
            Console.WriteLine($"Failed to clean unused plugin settings directory: {DirectoryPath}", e);
        }
    }
}
