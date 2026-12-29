using CommunityToolkit.Mvvm.DependencyInjection;
using iNKORE.UI.WPF.Modern;
using Microsoft.Extensions.Logging;
using STranslate.Helpers;
using STranslate.Plugin;
using STranslate.Views;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace STranslate.Core;

public class PluginContext(PluginMetaData metaData, string serviceId) : IPluginContext
{
    private IPluginSavable? _storage;
    private Action? _restoreBackup;
    private bool _saveRequested;
    private bool _released;

    internal bool DeferSaves { get; set; }

    internal ServicePromptSelection? PromptSelection { get; set; }

    public PluginMetaData MetaData => metaData;

    public ILogger Logger => Ioc.Default.GetRequiredService<ILoggerFactory>().CreateLogger(metaData.AssemblyName);

    public string GetTranslation(string key) => Ioc.Default.GetRequiredService<Internationalization>().GetTranslation(key);

    public IHttpService HttpService => Ioc.Default.GetRequiredService<IHttpService>();

    public IAudioPlayer AudioPlayer => Ioc.Default.GetRequiredService<IAudioPlayer>();

    public ISnackbar Snackbar => Ioc.Default.GetRequiredService<ISnackbar>();

    public INotification Notification => Ioc.Default.GetRequiredService<INotification>();

    public ImageQuality ImageQuality => Ioc.Default.GetRequiredService<Settings>().ImageQuality;

    public Task<LangEnum> DetectLanguageAsync(string text, CancellationToken cancellationToken = default) =>
        LanguageDetector.DetectSourceLanguageAsync(text, cancellationToken);

    public Window GetPromptEditWindow(ObservableCollection<Prompt> prompts, List<string>? roles = default)
    {
        var window = new PromptEditWindow(prompts, roles)
        {
            Owner = Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault()
        };

        ThemeManager.SetRequestedTheme(window, Enum.Parse<ElementTheme>(Ioc.Default.GetRequiredService<Settings>().ColorScheme.ToString()));

        return window;
    }

    public T LoadSettingStorage<T>() where T : new()
    {
        ObjectDisposedException.ThrowIf(_released, this);
        var storage = new PluginStorage<T>(metaData, serviceId);
        var data = DeferSaves ? storage.Load(out _restoreBackup) : storage.Load();

        if (data is LegacyPromptSettings settings && PromptSelection is { } selection)
        {
            try
            {
                storage.MigrateLegacyPrompts(selection, settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                Logger.LogWarning(ex, "服务 {ServiceId} 的旧提示词迁移失败，将在下次加载时重试。", serviceId);
            }
        }

        _storage = storage;
        if (storage.IsDefaultData)
            SaveSettingStorage<T>();

        return data;
    }

    public void SaveSettingStorage<T>() where T : new()
    {
        // 插件可能在 Init 中迁移并保存配置。初始化失败时保留原文件和备份。
        if (DeferSaves)
            _saveRequested = true;
        else
            _storage?.Save();
    }

    internal void CompleteInitialization()
    {
        // 先恢复再保存，确保迁移后的新配置以恢复的内容为备份。
        _restoreBackup?.Invoke();
        _restoreBackup = null;
        DeferSaves = false;
        if (_saveRequested) _storage?.Save();
    }

    public void ApplyTheme(Window window)
    {
        if (window == null)
            return;

        ThemeManager.SetRequestedTheme(window, Ioc.Default.GetRequiredService<Settings>().ColorScheme);
    }

    internal static void DeleteSettings(Service service)
    {
        var storage = new PluginStorage<object>(service.MetaData, service.ServiceID);
        storage.Delete();
        storage.Clean();
    }

    // Init 失败时只解除事件和存储引用，避免插件在释放过程中写回或删除配置。
    internal void Release()
    {
        _released = true;
        PromptSelection?.Dispose();
        PromptSelection = null;
        _restoreBackup = null;
        _storage = null;
    }

    public void Dispose()
    {
        if (_released) return;
        if (!DeferSaves)
        {
            var storage = _storage ?? new PluginStorage<object>(metaData, serviceId);
            storage.Delete();
            storage.Clean();
        }
        Release();
    }
}
