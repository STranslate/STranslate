using CommunityToolkit.Mvvm.ComponentModel;
using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Win32;
using STranslate.Controls;
using STranslate.Core;
using STranslate.Plugin;
using STranslate.Views;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;

namespace STranslate.Services;

public abstract partial class BaseService : ObservableObject, IDisposable
{
    protected abstract ServiceType ServiceType { get; }

    private readonly PluginManager _pluginManager;
    private readonly ServiceManager _serviceManager;
    private readonly PluginService _PluginService;
    private readonly ServiceSettings _serviceSettings;
    private readonly Internationalization _i18n;
    private bool _isInternalTrigger;

    protected List<ServiceData> SvcSettingDatas;
    protected Action? OnSvcPropertyChanged;

    [ObservableProperty] public partial ObservableCollection<PluginMetaData> Plugins { get; set; } = [];
    [ObservableProperty] public partial ObservableCollection<Service> Services { get; set; } = [];

    public BaseService(
        PluginManager pluginManager,
        ServiceManager serviceManager,
        PluginService PluginService,
        ServiceSettings serviceSettings,
        Internationalization i18n
        )
    {
        _pluginManager = pluginManager;
        _serviceManager = serviceManager;
        _PluginService = PluginService;
        _serviceSettings = serviceSettings;
        _i18n = i18n;

        SvcSettingDatas = ServiceType switch
        {
            ServiceType.Translation => _serviceSettings.TranSvcDatas,
            ServiceType.OCR => _serviceSettings.OcrSvcDatas,
            ServiceType.TTS => _serviceSettings.TtsSvcDatas,
            ServiceType.Vocabulary => _serviceSettings.VocabularySvcDatas,
            _ => _serviceSettings.TranSvcDatas,
        };

        _PluginService.PluginMetaDatas.CollectionChanged += OnPluginMetaDatasCollectionChanged;
        Services.CollectionChanged += OnServicesCollectionChanged;
    }

    public virtual T? GetActiveSvc<T>() where T : class, IPlugin =>
        ResolvePlugin<T>(Services.FirstOrDefault(s => s.IsEnabled));

    protected static T? ResolvePlugin<T>(Service? service) where T : class, IPlugin =>
        service != null && service.Supports<T>() && service.TryInitialize()
            ? service.InitializedPlugin as T
            : null;

    public async Task<Service?> AddAsync()
    {
        if (Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() is not { } owner) return null;
        var titleKey = ServiceType switch
        {
            ServiceType.Translation => "AddTranslationService",
            ServiceType.OCR => "AddOcrService",
            ServiceType.TTS => "AddTtsService",
            ServiceType.Vocabulary => "AddVocabularyService",
            _ => "AddService"
        };
        var contentDialog = new ServiceContentDialog(_i18n.GetTranslation(titleKey), Plugins);
        if (await contentDialog.ShowAsync(owner) == ContentDialogResult.Primary)
        {
            if (contentDialog.Result is PluginMetaData metaData)
            {
                return AddFromPlugin(metaData);
            }
        }

        return default;
    }

    internal Service AddFromPlugin(PluginMetaData metaData)
    {
        var service = _serviceManager.AddService(metaData, ServiceType);
        // 非翻译服务默认关闭
        if (ServiceType != ServiceType.Translation)
            service.IsEnabled = false;
        Services.Add(service);
        return service;
    }

    public virtual async Task<bool> DeleteAsync(Service service)
    {
        if (Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() is not { } owner) return false;
        var dialog = new ContentDialog
        {
            Title = _i18n.GetTranslation("ConfirmDelete"),
            PrimaryButtonText = _i18n.GetTranslation("Delete"),
            CloseButtonText = _i18n.GetTranslation("Close"),
            DefaultButton = ContentDialogButton.Close,
            Content = string.Format(_i18n.GetTranslation("ConfirmDeleteService"), service.DisplayName),
        };

        if (await dialog.ShowAsync(owner) != ContentDialogResult.Primary) return false;

        try
        {
            _serviceManager.RemoveService(service, ServiceType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = string.Format(_i18n.GetTranslation("DeleteFailed"), service.DisplayName, ex.Message);
            AppMessageBox.Show(message, Constant.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        Services.Remove(service);
        return true;
    }

    public Service? Duplicate(Service service)
    {
        var result = _serviceManager.DuplicateService(service, ServiceType);
        if (result == null)
            return null;

        Services.Insert(Services.IndexOf(service) + 1, result);
        return result;
    }

    /// <summary>
    /// 更换服务图标：将用户选择的图片拷贝到插件设置目录的 icons 子目录，并设置服务图标。
    /// </summary>
    public async Task<bool> ChangeIconAsync(Service service)
    {
        var dialog = new OpenFileDialog
        {
            Title = _i18n.GetTranslation("ChangeIcon"),
            Filter = "Image files (*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.svg)|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.svg"
        };
        if (dialog.ShowDialog() != true)
            return false;

        SetIcon(service, dialog.FileName);
        return true;
    }

    internal static void SetIcon(Service service, string sourcePath)
    {
        var iconsDir = Path.Combine(service.MetaData.PluginSettingsDirectoryPath, "icons");
        Directory.CreateDirectory(iconsDir);

        var destName = $"{service.ServiceID}{Path.GetExtension(sourcePath)}";
        var destPath = Path.Combine(iconsDir, destName);

        // 先拷贝新图再清理其他扩展名，避免选中当前图标时先删除源文件。
        if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            File.Copy(sourcePath, destPath, overwrite: true);
        foreach (var f in Directory.EnumerateFiles(iconsDir, $"{service.ServiceID}.*"))
        {
            PluginIconCache.Shared.Invalidate(f);
            if (!string.Equals(f, destPath, StringComparison.OrdinalIgnoreCase)) Helper.TryDeleteFile(f);
        }

        service.IconPath = destPath;  // setter 始终触发通知，UI 重新加载；同时落盘相对路径
    }

    /// <summary>
    /// 重置服务图标为插件默认图标，并删除已拷贝的自定义图标文件。
    /// </summary>
    public void ResetIcon(Service service)
    {
        // 删除自定义图标文件（若有）
        if (!string.IsNullOrEmpty(service.IconPath) &&
            service.IconPath != service.MetaData.IconPath)
        {
            var iconsDir = Path.GetDirectoryName(service.IconPath);
            Helper.TryDeleteFile(service.IconPath);
            PluginIconCache.Shared.Invalidate(service.IconPath);

            // 图标文件删除后若 icons 目录为空，一并清理
            if (!string.IsNullOrEmpty(iconsDir) &&
                Directory.Exists(iconsDir) &&
                !Directory.EnumerateFileSystemEntries(iconsDir).Any())
            {
                Helper.TryDeleteDirectory(iconsDir);
            }
        }
        PluginIconCache.Shared.Invalidate(service.MetaData.IconPath);
        service.IconPath = string.Empty;  // getter 回退 MetaData.IconPath，触发落盘 null
    }

    protected virtual void LoadPlugins<T>() where T : IPlugin
    {
        _pluginManager.GetPluginMetaDatas<T>()
            .ToList()
            .ForEach(Plugins.Add);
    }

    protected virtual void LoadServices<T>() where T : class, IPlugin =>
        _serviceManager.AllServices
            .Where(p => p.Supports<T>())
            .OrderBy(s => GetServiceOrder(s.ServiceID))
            .ToList()
            .ForEach(Services.Add);

    protected virtual void LoadServices<T1, T2>() where T1 : class, IPlugin where T2 : class, IPlugin =>
        _serviceManager.AllServices
            .Where(p => p.Supports<T1>() || p.Supports<T2>())
            .OrderBy(s => GetServiceOrder(s.ServiceID))
            .ToList()
            .ForEach(Services.Add);

    private int GetServiceOrder(string serviceId)
    {
        var index = SvcSettingDatas.FindIndex(d => d.SvcID == serviceId);
        return index == -1 ? int.MaxValue : index;
    }

    private void OnPluginMetaDatasCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems == null)
            return;

        foreach (PluginMetaData metaData in e.NewItems)
        {
            var matches = ServiceType switch
            {
                ServiceType.Translation => metaData.Supports<ITranslatePlugin>() || metaData.Supports<IDictionaryPlugin>(),
                ServiceType.OCR => metaData.Supports<IOcrPlugin>(),
                ServiceType.TTS => metaData.Supports<ITtsPlugin>(),
                ServiceType.Vocabulary => metaData.Supports<IVocabularyPlugin>(),
                _ => false
            };
            if (matches)
                Plugins.Add(metaData);
        }
    }

    private void OnServicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
        {
            // 更新服务顺序
            var oldIndex = e.OldStartingIndex;
            var newIndex = e.NewStartingIndex;
            if (oldIndex != newIndex && oldIndex >= 0 && newIndex >= 0 && oldIndex < Services.Count && newIndex < Services.Count)
            {
                var svc = Services[newIndex];
                var svcSetting = SvcSettingDatas.FirstOrDefault(s => s.SvcID == svc.ServiceID);
                if (svcSetting != null)
                {
                    SvcSettingDatas.Remove(svcSetting);
                    SvcSettingDatas.Insert(newIndex, svcSetting);
                    _serviceSettings.Save();
                }
            }
            return;
        }
        if (e.NewItems != null)
        {
            foreach (Service service in e.NewItems)
            {
                service.PropertyChanged += OnServicePropertyChanged;
            }
        }
        if (e.OldItems != null)
        {
            foreach (Service service in e.OldItems)
            {
                service.PropertyChanged -= OnServicePropertyChanged;
            }
        }
    }

    private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Service svc ||
            e.PropertyName is nameof(Service.InitializedPlugin) or nameof(Service.InitializationFailed))
            return;

        OnSvcPropertyChanged?.Invoke();

        var svcSetting = SvcSettingDatas.FirstOrDefault(s => s.SvcID == svc.ServiceID);
        if (svcSetting == null)
            return;

        switch (e.PropertyName)
        {
            case nameof(Service.IsEnabled):
                if (ServiceType == ServiceType.Translation)
                {
                    svcSetting.IsEnabled = svc.IsEnabled;
                    _serviceSettings.Save();
                }
                else
                {
                    HandleServiceEnabledChanged(svc, svcSetting);
                }
                break;
            case nameof(Service.DisplayName):
                svcSetting.Name = svc.DisplayName;
                _serviceSettings.Save();
                break;
            case nameof(Service.IconPath):
                // 回退场景（空或等于插件图标）清空持久化值；否则存相对路径
                svcSetting.IconPath = string.IsNullOrEmpty(svc.IconPath) || svc.IconPath == svc.MetaData.IconPath
                    ? null
                    : Helper.ToRelativeIconPath(svc.IconPath, svc.MetaData.PluginSettingsDirectoryPath);
                _serviceSettings.Save();
                break;
            case nameof(TranslationOptions.AutoBackTranslation):
                if (svcSetting.Options != null && svc.Options != null)
                {
                    svcSetting.Options.AutoBackTranslation = svc.Options.AutoBackTranslation;
                    _serviceSettings.Save();
                }
                break;
            case nameof(TranslationOptions.ExecMode):
                if (svcSetting.Options != null && svc.Options != null)
                {
                    svcSetting.Options.ExecMode = svc.Options.ExecMode;
                    _serviceSettings.Save();
                }
                break;
        }
    }

    private void HandleServiceEnabledChanged(Service service, ServiceData svcSetting)
    {
        if (!service.IsEnabled)
        {
            svcSetting.IsEnabled = false;
            if (_isInternalTrigger) return;
            _serviceSettings.Save();
            return;
        }

        // 批量处理：确保只有一个服务启用
        EnsureSingleServiceEnabled(service, svcSetting);
    }

    private void EnsureSingleServiceEnabled(Service enabledService, ServiceData enabledSvcSetting)
    {
        try
        {
            _isInternalTrigger = true;

            // 批量禁用其他服务的UI状态
            foreach (var otherService in Services.Where(s => s != enabledService && s.IsEnabled))
            {
                otherService.IsEnabled = false;
            }

            // 批量更新设置数据
            foreach (var svcData in SvcSettingDatas.Where(x => x.IsEnabled && x.SvcID != enabledService.ServiceID))
            {
                svcData.IsEnabled = false;
            }

            // 设置当前服务为启用状态
            enabledSvcSetting.IsEnabled = true;

            // 一次性保存所有更改
            _serviceSettings.Save();
        }
        finally
        {
            _isInternalTrigger = false;
        }
    }

    public virtual void Dispose()
    {
        _PluginService.PluginMetaDatas.CollectionChanged -= OnPluginMetaDatasCollectionChanged;
        Services.CollectionChanged -= OnServicesCollectionChanged;
    }
}
