using Microsoft.Extensions.Logging;
using STranslate.Plugin;
using System.IO;

namespace STranslate.Core;

public class ServiceManager
{
    private readonly PromptLibrary _promptLibrary;
    private readonly PluginManager _pluginManager;
    private readonly ServiceSettings _serviceSettings;
    private readonly ILogger<ServiceManager> _logger;
    private readonly List<Service> _services;
    private bool _resolvingPromptUsers;

    public ServiceManager(PluginManager pluginManager, ServiceSettings serviceSettings, ILogger<ServiceManager> logger, PromptLibrary promptLibrary)
    {
        _promptLibrary = promptLibrary;
        _pluginManager = pluginManager;
        _serviceSettings = serviceSettings;
        _logger = logger;
        _services = [];

        Directory.CreateDirectory(DataLocation.PluginSettingsDirectory);
    }
    public IEnumerable<Service> AllServices => _services;

    internal string[] GetPromptUsers(string promptId) => GetPromptUsers(new HashSet<string> { promptId });

    internal string[] GetPromptUsers(IReadOnlySet<string> promptIds)
    {
        if (promptIds.Count == 0) return [];
        // 模板类别由插件实例提供。迁移旧提示词会同步刷新页面，重入查询只读取已发布的实例。
        if (!_resolvingPromptUsers)
        {
            _resolvingPromptUsers = true;
            try
            {
                foreach (var service in AllServices.Where(s => s.Supports<ISharedPromptPlugin>()))
                {
                    // 显式选择已落盘，即使升级后无法初始化，也要在删除确认中列出使用者。
                    if (_promptLibrary.GetExplicitSelection(service.ServiceID) == null)
                        service.TryInitialize();
                }
            }
            finally { _resolvingPromptUsers = false; }
        }
        return AllServices
            .Where(service => service.Supports<ISharedPromptPlugin>() &&
                (service.InitializedPlugin is ISharedPromptPlugin shared
                    ? promptIds.Contains(shared.PromptSelection.SelectedPromptId)
                    : _promptLibrary.GetExplicitSelection(service.ServiceID) is { } id && promptIds.Contains(id)))
            .Select(service => service.DisplayName).ToArray();
    }

    public void LoadServices()
    {
        // 遍历所有插件目录，删除服务配置目录和缓存目录
        var directories = new string[] { DataLocation.PluginSettingsDirectory, DataLocation.PluginCacheDirectory }
            .SelectMany(Directory.EnumerateDirectories);

        foreach (var directory in directories)
        {
            if (Helper.ShouldDeleteDirectory(directory))
            {
                Helper.TryDeleteDirectory(directory);
                continue;
            }
        }

        var serviceDataCollections = new List<ServiceData>[]
        {
            _serviceSettings.TranSvcDatas,
            _serviceSettings.OcrSvcDatas,
            _serviceSettings.TtsSvcDatas,
            _serviceSettings.VocabularySvcDatas,
        };

        var configured = serviceDataCollections.SelectMany(collection => collection).ToArray();
        var svcJsonNames = new HashSet<string>();
        foreach (var metaData in _pluginManager.AllPluginMetaDatas)
            svcJsonNames.UnionWith(RestoreServices(metaData, configured));

        var lossSvcs = configured.Select(data => data.SvcID).Except(svcJsonNames).ToHashSet();
        if (lossSvcs.Count != 0)
        {
            foreach (var serviceId in lossSvcs) _promptLibrary.ForgetService(serviceId);
            _serviceSettings.TranSvcDatas.RemoveAll(s => lossSvcs.Contains(s.SvcID));
            _serviceSettings.OcrSvcDatas.RemoveAll(s => lossSvcs.Contains(s.SvcID));
            _serviceSettings.TtsSvcDatas.RemoveAll(s => lossSvcs.Contains(s.SvcID));
            _serviceSettings.VocabularySvcDatas.RemoveAll(s => lossSvcs.Contains(s.SvcID));
            _serviceSettings.Save();

            // 删除丢失服务对应的JSON文件，并清理空目录
            TryCleanupLostServiceFiles(lossSvcs);

            _logger.LogWarning($"发现丢失的服务配置，已自动移除: {string.Join(", ", lossSvcs)}");
        }

        if (!_serviceSettings.TranSvcDatas.Select(x => x.SvcID).Contains(_serviceSettings.ReplaceSvcID))
        {
            _serviceSettings.ReplaceSvcID = string.Empty;
            _serviceSettings.Save();

            _logger.LogInformation("替换服务已重置为空，因为之前设置的服务不存在。");
        }

        if (!_serviceSettings.TranSvcDatas.Select(x => x.SvcID).Contains(_serviceSettings.ImageTranslateSvcID))
        {
            _serviceSettings.ImageTranslateSvcID = string.Empty;
            _serviceSettings.Save();

            _logger.LogInformation("图片翻译服务已重置为空，因为之前设置的服务不存在。");
        }

        if (!_serviceSettings.OcrSvcDatas.Select(x => x.SvcID).Contains(_serviceSettings.ImageTranslateOcrSvcID))
        {
            _serviceSettings.ImageTranslateOcrSvcID = string.Empty;
            _serviceSettings.Save();

            _logger.LogInformation("图片翻译OCR服务已重置为空，因为之前设置的服务不存在。");
        }
    }

    // 只恢复同时存在 ServiceData 和插件配置文件的服务，并保留用户配置的顺序。
    internal HashSet<string> RestoreServices(PluginMetaData metaData, IEnumerable<ServiceData> configured)
    {
        var directory = metaData.PluginSettingsDirectoryPath;
        if (!Directory.Exists(directory)) return [];

        var files = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .ToHashSet();
        foreach (var data in configured)
        {
            if (files.Contains(data.SvcID))
                _services.Add(CreateService(metaData, data));
        }
        return files;
    }

    /// <summary>
    /// 添加新的翻译服务实例
    /// </summary>
    /// <param name="metaData">插件元数据</param>
    /// <param name="type">服务类型</param>
    /// <returns>新创建的服务实例</returns>
    public Service AddService(PluginMetaData metaData, ServiceType type)
    {
        var service = CreateService(metaData);
        try
        {
            // 新服务需要立即创建默认配置文件，否则下次启动时无法匹配。
            service.Initialize();
        }
        catch
        {
            _promptLibrary.ForgetService(service.ServiceID);
            service.Dispose();
            throw;
        }
        _services.Add(service);

        var serviceDataCollection = GetServiceDataCollection(type);
        serviceDataCollection.Add(new ServiceData(service.ServiceID, service.DisplayName, service.IsEnabled));
        _serviceSettings.Save();
        return service;
    }

    /// <summary>
    /// 创建服务的独立副本，并复制其持久化配置。
    /// </summary>
    /// <param name="source">要复制的服务。</param>
    /// <param name="serviceType">服务类型。</param>
    /// <returns>复制成功时返回新服务；失败时返回 <see langword="null"/>。</returns>
    internal Service? DuplicateService(Service source, ServiceType serviceType)
    {
        var serviceDataCollection = GetServiceDataCollection(serviceType);
        var sourceDataIndex = serviceDataCollection.FindIndex(data => data.SvcID == source.ServiceID);
        if (sourceDataIndex < 0)
        {
            _logger.LogWarning(
                "无法复制 {ServiceType} 服务 {ServiceID}，因为未找到对应的服务配置。",
                serviceType,
                source.ServiceID);
            return null;
        }

        var duplicateServiceId = Guid.NewGuid().ToString("N");
        var duplicateData = CreateDuplicateServiceData(source, duplicateServiceId, serviceType);
        Service? duplicate = null;

        try
        {
            // 首次复制前先迁移源服务的旧提示词（包括只存在于 .bak 的情况），防止重复导入。
            var usesSharedPrompts = source.Supports<ISharedPromptPlugin>();
            if (usesSharedPrompts && source.InitializedPlugin == null && !_promptLibrary.HasMigratedLegacyPrompts(source.ServiceID))
                source.Initialize();

            CopyPluginSettings(source, duplicateServiceId);
            duplicateData.IconPath = CopyCustomIcon(source, duplicateServiceId);

            duplicate = CreateService(source.MetaData, duplicateData);
            // 初始化副本前继承迁移记录，复制来的旧配置可能仍带有 Prompts。
            if (usesSharedPrompts)
                _promptLibrary.CopyServiceSelection(source.ServiceID, duplicateServiceId);
            duplicate.Initialize();

            var sourceRuntimeIndex = _services.IndexOf(source);
            if (sourceRuntimeIndex >= 0)
                _services.Insert(sourceRuntimeIndex + 1, duplicate);
            else
                _services.Add(duplicate);

            serviceDataCollection.Insert(sourceDataIndex + 1, duplicateData);
            _serviceSettings.Save();
            return duplicate;
        }
        catch (Exception ex)
        {
            RollbackDuplicateService(duplicate, duplicateData, source.MetaData, serviceDataCollection);
            _logger.LogError(
                ex,
                "复制 {ServiceType} 服务 {ServiceID} 失败，已清理新服务 {DuplicateServiceID} 的数据。",
                serviceType,
                source.ServiceID,
                duplicateServiceId);
            return null;
        }
    }

    /// <summary>
    /// 移除服务实例
    /// </summary>
    /// <param name="service">要移除的服务实例</param>
    /// <param name="type">服务类型</param>
    public void RemoveService(Service service, ServiceType type)
    {
        var serviceDataCollection = GetServiceDataCollection(type);
        service.Dispose();

        // 清理服务自定义图标文件（不影响插件默认图标）
        if (!string.IsNullOrEmpty(service.IconPath) &&
            service.IconPath != service.MetaData.IconPath)
        {
            Helper.TryDeleteFile(service.IconPath);
            PluginIconCache.Shared.Invalidate(service.IconPath);
        }

        _services.Remove(service);
        if (serviceDataCollection.RemoveAll(data => data.SvcID == service.ServiceID) > 0)
            _serviceSettings.Save();
        try
        {
            _promptLibrary.ForgetService(service.ServiceID);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "服务 {ServiceID} 已删除，清理提示词关联失败。", service.ServiceID);
        }
    }

    private List<ServiceData> GetServiceDataCollection(ServiceType type)
    {
        return type switch
        {
            ServiceType.Translation => _serviceSettings.TranSvcDatas,
            ServiceType.OCR => _serviceSettings.OcrSvcDatas,
            ServiceType.TTS => _serviceSettings.TtsSvcDatas,
            ServiceType.Vocabulary => _serviceSettings.VocabularySvcDatas,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "不支持的服务类型")
        };
    }

    private static ServiceData CreateDuplicateServiceData(
        Service source,
        string duplicateServiceId,
        ServiceType serviceType) => new()
    {
        SvcID = duplicateServiceId,
        Name = $"{source.DisplayName}_New",
        // OCR、TTS 和生词本只允许单个服务启用，复制不能改变当前服务选择。
        IsEnabled = serviceType == ServiceType.Translation && source.IsEnabled,
        Options = source.Options == null
            ? null
            : new TranslationOptions
            {
                ExecMode = source.Options.ExecMode,
                AutoBackTranslation = source.Options.AutoBackTranslation
            }
    };

    private static void CopyPluginSettings(Service source, string duplicateServiceId)
    {
        var sourcePath = GetPluginSettingsPath(source.MetaData, source.ServiceID);
        var destinationPath = GetPluginSettingsPath(source.MetaData, duplicateServiceId);

        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("未找到待复制服务的插件配置文件。", sourcePath);

        Directory.CreateDirectory(source.MetaData.PluginSettingsDirectoryPath);
        File.Copy(sourcePath, destinationPath);
        // 延迟初始化的源配置尚未经过插件的强类型校验。让副本独立尝试恢复，避免初始化或改写源服务。
        if (source.InitializedPlugin == null && File.Exists(sourcePath + ".bak"))
            File.Copy(sourcePath + ".bak", destinationPath + ".bak");
    }

    private static string? CopyCustomIcon(Service source, string duplicateServiceId)
    {
        if (string.IsNullOrEmpty(source.IconPath) || source.IconPath == source.MetaData.IconPath)
            return null;

        var iconsDirectory = Path.Combine(source.MetaData.PluginSettingsDirectoryPath, "icons");
        var destinationPath = Path.Combine(iconsDirectory, $"{duplicateServiceId}{Path.GetExtension(source.IconPath)}");

        Directory.CreateDirectory(iconsDirectory);
        File.Copy(source.IconPath, destinationPath);
        return Helper.ToRelativeIconPath(destinationPath, source.MetaData.PluginSettingsDirectoryPath);
    }

    private void RollbackDuplicateService(
        Service? duplicate,
        ServiceData duplicateData,
        PluginMetaData metaData,
        List<ServiceData> serviceDataCollection)
    {
        if (duplicate != null)
        {
            _services.Remove(duplicate);
            try
            {
                duplicate.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "释放未完成复制的服务 {ServiceID} 时发生异常。", duplicate.ServiceID);
            }
        }

        _promptLibrary.ForgetService(duplicateData.SvcID);
        serviceDataCollection.Remove(duplicateData);

        var settingsPath = GetPluginSettingsPath(metaData, duplicateData.SvcID);
        Helper.TryDeleteFile(settingsPath);
        Helper.TryDeleteFile($"{settingsPath}.bak");
        Helper.TryDeleteFile($"{settingsPath}.tmp");

        if (string.IsNullOrEmpty(duplicateData.IconPath))
            return;

        var iconPath = Helper.ToAbsoluteIconPath(duplicateData.IconPath, metaData.PluginSettingsDirectoryPath);
        Helper.TryDeleteFile(iconPath);

        var iconsDirectory = Path.GetDirectoryName(iconPath);
        if (!string.IsNullOrEmpty(iconsDirectory) &&
            Directory.Exists(iconsDirectory) &&
            !Directory.EnumerateFileSystemEntries(iconsDirectory).Any())
        {
            Helper.TryDeleteDirectory(iconsDirectory);
        }
    }

    private static string GetPluginSettingsPath(PluginMetaData metaData, string serviceId) =>
        Path.Combine(metaData.PluginSettingsDirectoryPath, $"{serviceId}{StorageBase<ServiceSettings>.FileSuffix}");

    private Service CreateService(PluginMetaData metaData, ServiceData? settings = null)
    {
        var metaDataClone = metaData.Clone();
        var serviceID = settings?.SvcID ?? Guid.NewGuid().ToString("N");

        var service = new Service
        {
            RuntimeFactory = CreateRuntime,
            DeleteSettings = PluginContext.DeleteSettings,
            Logger = _logger,
            ServiceID = serviceID,
            MetaData = metaDataClone,
            IsEnabled = settings?.IsEnabled ?? false,
            DisplayName = settings?.Name ?? metaDataClone.Name,
            IconPath = string.IsNullOrEmpty(settings?.IconPath)
                ? string.Empty
                : Helper.ToAbsoluteIconPath(settings.IconPath, metaDataClone.PluginSettingsDirectoryPath)
        };

        // 针对翻译/词典插件，设置执行模式和自动回译选项尝试从缓存加载
        if (service.Supports<ITranslatePlugin>() || service.Supports<IDictionaryPlugin>())
        {
            service.Options ??= new TranslationOptions();
            service.Options.ExecMode = settings?.Options?.ExecMode ?? ExecutionMode.Automatic;
            service.Options.AutoBackTranslation = settings?.Options?.AutoBackTranslation ?? false;
        }
        return service;
    }

    private (IPlugin Plugin, IPluginContext Context) CreateRuntime(Service service)
    {
        var plugin = service.MetaData.CreatePluginService();
        var context = new PluginContext(service.MetaData, service.ServiceID) { DeferSaves = true };
        try
        {
            if (plugin is ISharedPromptPlugin shared)
            {
                context.PromptSelection = new ServicePromptSelection(
                    _promptLibrary, service.ServiceID, shared.PromptKind, service.DisplayName, _logger);
                shared.PromptSelection = context.PromptSelection;
            }
            plugin.Init(context);
            context.CompleteInitialization();
            return (plugin, context);
        }
        catch
        {
            context.Release();
            try { plugin.Dispose(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "释放初始化失败的服务 {ServiceID} 时发生异常。", service.ServiceID);
            }
            throw;
        }
    }

    /// <summary>
    /// 尝试删除与丢失的服务关联的配置文件和目录。
    /// </summary>
    /// <remarks>
    /// 此方法会移除以指定服务标识命名的配置文件，并在其父目录变为空时将其删除。文件或目录删除过程中遇到的错误会被记录下来，但不会中止清理过程。
    /// </remarks>
    /// <param name="lossSvcs">这是一组服务标识符，用于代表那些需要清理配置文件的服务。每个标识符都用于定位并删除相应的文件。</param>
    private void TryCleanupLostServiceFiles(IEnumerable<string> lossSvcs)
    {
        foreach (var svcId in lossSvcs)
        {
            var directories = Directory.EnumerateDirectories(DataLocation.PluginSettingsDirectory);
            foreach (var dir in directories)
            {
                var filePath = Path.Combine(dir, $"{svcId}.json");
                if (File.Exists(filePath))
                {
                    try
                    {
                        File.Delete(filePath);
                        _logger.LogInformation($"已删除丢失服务的配置文件: {filePath}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"删除丢失服务配置文件失败: {filePath}");
                    }
                    // 检查目录是否为空，若为空则删除该目录
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        try
                        {
                            Directory.Delete(dir);
                            _logger.LogInformation($"已删除空的服务配置目录: {dir}");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, $"删除空服务配置目录失败: {dir}");
                        }
                    }
                }
            }
        }
    }
}
