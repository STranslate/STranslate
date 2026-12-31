using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.Logging;
using STranslate.Plugin;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace STranslate.Core;

internal enum PluginUpgradeState
{
    None,
    PendingRestart,
    Invalid
}

public class PluginManager : IDisposable
{
    private readonly ILogger<PluginManager> _logger;
    private readonly List<PluginMetaData> _pluginMetaDatas;
    private readonly string _tempExtractPath;
    private bool _disposed = false;

    public PluginManager(ILogger<PluginManager> logger)
    {
        _logger = logger;
        _pluginMetaDatas = [];
        _tempExtractPath = Path.Combine(Path.GetTempPath(), Constant.TmpPluginFolderName);

        Directory.CreateDirectory(Constant.PreinstalledDirectory);
        Directory.CreateDirectory(DataLocation.PluginsDirectory);
        Directory.CreateDirectory(DataLocation.PluginCacheDirectory);
        Directory.CreateDirectory(_tempExtractPath);
    }

    /// <summary>
    /// 所有已加载的插件元数据
    /// </summary>
    public IEnumerable<PluginMetaData> AllPluginMetaDatas => _pluginMetaDatas;

    /// <summary>
    /// 获取指定类型的插件元数据
    /// </summary>
    /// <typeparam name="T">插件类型</typeparam>
    /// <returns>匹配的插件元数据</returns>
    public IEnumerable<PluginMetaData> GetPluginMetaDatas<T>() where T : IPlugin
        => _pluginMetaDatas.Where(d => d.Supports<T>());

    public void LoadPlugins()
    {
        var results = LoadPluginMetaDatasFromDirectories(DataLocation.PluginDirectories);
        foreach (var result in results)
        {
            if (result.IsSuccess && result.PluginMetaData != null)
            {
                _pluginMetaDatas.Add(result.PluginMetaData);
            }
            else
            {
                _logger.LogError($"Failed to load plugin {result.PluginName}: {result.ErrorMessage}");
            }
        }
    }

    public PluginInstallResult InstallPlugin(string spkgFilePath)
    {
        if (!TryValidatePackagePath(spkgFilePath, out var validationError))
        {
            return PluginInstallResult.Fail(validationError);
        }

        var extractPath = GetTmpExtractionPath(spkgFilePath);
        _logger.LogTrace($"Loading plugin from SPKG: {Path.GetFileNameWithoutExtension(spkgFilePath)}");

        bool isError = false;
        try
        {
            Helper.TryDeleteDirectory(extractPath);
            Directory.CreateDirectory(extractPath);
            _logger.LogTrace($"Extracting SPKG to temporary path: {extractPath}");
            ZipFile.ExtractToDirectory(spkgFilePath, extractPath);

            _logger.LogTrace($"Reading plugin metadata from extracted path: {extractPath}");
            var metaData = GetPluginMeta(extractPath);
            if (metaData == null || string.IsNullOrWhiteSpace(metaData.PluginID))
            {
                isError = true;
                var message = "Invalid plugin structure: " + JsonSerializer.Serialize(metaData);
                _logger.LogError(message);
                return PluginInstallResult.Fail(message);
            }

            var existPluginMetaData = _pluginMetaDatas.FirstOrDefault(x => x.PluginID == metaData.PluginID);
            if (existPluginMetaData != null)
            {
                _logger.LogTrace($"Plugin '{existPluginMetaData.Name}({existPluginMetaData.Version})' with ID {metaData.PluginID} is already installed.");
                var i18n = Ioc.Default.GetRequiredService<Internationalization>();
                var conflict = GetUpgradeConflict(existPluginMetaData, metaData.Version, i18n.GetTranslation);
                if (conflict != null)
                {
                    isError = true;
                    return conflict;
                }

                return CheckSamePluginVersion(existPluginMetaData, metaData, i18n);
            }

            var loadResult = GoonInstallPlugin(extractPath, metaData);
            if (!loadResult.IsSuccess || loadResult.PluginMetaData == null)
            {
                isError = true;
                var message = "Failed to load plugin after installation: " + loadResult.ErrorMessage;
                _logger.LogError(message);
                return PluginInstallResult.Fail(message);
            }

            var installedPlugin = loadResult.PluginMetaData;
            _pluginMetaDatas.Add(installedPlugin);

            _logger.LogTrace($"Loading language resources for plugin: {installedPlugin.Name}");
            LoadPluginLanguageResources(installedPlugin.PluginDirectory);
            return PluginInstallResult.Success(installedPlugin);
        }
        catch (Exception ex)
        {
            isError = true;
            _logger.LogError(ex, $"Unexpected error loading plugin from SPKG {spkgFilePath}.");
            return PluginInstallResult.Fail("Unexpected error loading plugin from SPKG " + spkgFilePath + ": " + ex.Message);
        }
        finally
        {
            if (isError)
            {
                // 出现错误时，尝试清理提取目录
                _logger.LogTrace($"Cleaning up extraction directory due to error: {extractPath}");
                Helper.TryDeleteDirectory(extractPath);
            }
        }
    }

    internal static PluginUpgradeState GetUpgradeState(PluginMetaData plugin)
    {
        var stage = plugin.PluginDirectory + Constant.NeedUpgrade;
        if (string.IsNullOrEmpty(plugin.PluginDirectory) || !Directory.Exists(stage))
            return PluginUpgradeState.None;

        // 只检查暂存文件，不加载程序集，也不覆盖或清理异常的暂存目录。
        if (!File.Exists(Path.Combine(plugin.PluginDirectory, Constant.NeedDelete))
            || File.Exists(Path.Combine(stage, Constant.NeedDelete)))
            return PluginUpgradeState.Invalid;

        var staged = GetPluginMeta(stage, null);
        if (staged == null || string.IsNullOrWhiteSpace(staged.PluginID) || staged.PluginID != plugin.PluginID
            || !Path.GetFullPath(staged.ExecuteFilePath).StartsWith(Path.GetFullPath(stage) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)
            || !Version.TryParse(staged.Version, out var version)
            || (Version.TryParse(plugin.Version, out var installed) && version <= installed))
            return PluginUpgradeState.Invalid;

        return PluginUpgradeState.PendingRestart;
    }

    public bool UpgradePlugin(PluginMetaData oldPlugin, string spkgFilePath)
    {
        try
        {
            _logger.LogTrace($"Upgrading plugin {oldPlugin.Name} from package: {spkgFilePath}");
            var extractPath = GetTmpExtractionPath(spkgFilePath);

            if (!Directory.Exists(extractPath))
            {
                _logger.LogError($"Upgrade failed because extraction directory was missing: {extractPath}");
                return false;
            }

            // 标记旧插件目录以便在重启时删除
            MarkDirectoryForDeletion(oldPlugin.PluginDirectory);

            // 将新插件移动到目标位置
            var targetPath = oldPlugin.PluginDirectory + Constant.NeedUpgrade;
            Helper.MoveDirectory(extractPath, targetPath);
            PluginIconCache.Shared.Invalidate(oldPlugin.IconPath);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Failed to upgrade plugin {oldPlugin.Name}.");
            return false;
        }
    }

    public bool UninstallPlugin(PluginMetaData metaData)
    {
        var combineName = Helper.GetPluginDicrtoryName(metaData);
        var stagedPluginDirectory = metaData.PluginDirectory + Constant.NeedUpgrade;

        // 标记相关目录以便在下次启动时删除
        MarkDirectoryForDeletion(metaData.PluginDirectory);
        MarkDirectoryForDeletion(stagedPluginDirectory);
        MarkDirectoryForDeletion(Path.Combine(DataLocation.PluginSettingsDirectory, combineName));
        MarkDirectoryForDeletion(Path.Combine(DataLocation.PluginCacheDirectory, combineName));

        PluginIconCache.Shared.Invalidate(metaData.IconPath);
        _pluginMetaDatas.Remove(metaData);

        return true;
    }

    #region IDisposable

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                try
                {
                    if (Directory.Exists(_tempExtractPath))
                    {
                        Directory.Delete(_tempExtractPath, true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Failed to cleanup temp files: {ex.Message}");
                }
            }

            _disposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
#pragma warning disable CA1816
        GC.SuppressFinalize(this);
#pragma warning restore CA1816
    }

    ~PluginManager()
    {
        Dispose(disposing: false);
    }

    #endregion

    #region Private Methods

    #region 插件加载

    private List<PluginLoadResult> LoadPluginMetaDatasFromDirectories(params string[] pluginDirectories)
    {
        var allPluginMetaDatas = GetAllPluginMetaData(pluginDirectories);
        var (uniqueList, duplicateList) = GetUniqueLatestPluginMeta(allPluginMetaDatas);

        LogDuplicatePlugins(duplicateList);

        var results = new List<PluginLoadResult>();
        foreach (var metaData in uniqueList)
        {
            var result = LoadPluginPairFromMetaData(metaData);
            results.Add(result);
        }

        LogPluginLoadResults(results);

        return results;
    }

    internal static PluginLoadResult LoadPluginPairFromMetaData(PluginMetaData metaData, bool allowDeferred = true)
    {
        try
        {
            var path = metaData.ExecuteFilePath;
            // 同一插件入口的重试沿用原加载上下文，避免每次失败都常驻一份程序集。
            PluginAssemblyLoader? loader = null;
            Type LoadType() => (loader ??= new PluginAssemblyLoader(path)).LoadPluginType();

            var declared = metaData.TryDeferPluginType(LoadType);
            if (!declared) metaData.PluginType = LoadType();

            // 配置路径使用程序集本名。启动时只读 PE 元数据，直接安装时立即验证入口和声明。
            var identity = declared && allowDeferred
                ? AssemblyName.GetAssemblyName(path)
                : metaData.PluginType!.Assembly.GetName();
            metaData.AssemblyName = identity.Name ?? throw new InvalidDataException("插件程序集名称为空。");

            var combineName = Helper.GetPluginDicrtoryName(metaData);
            // 插件服务数据加载路径
            metaData.PluginSettingsDirectoryPath = Path.Combine(DataLocation.PluginSettingsDirectory, combineName);
            // 插件自己确保目录存在
            metaData.PluginCacheDirectoryPath = Path.Combine(DataLocation.PluginCacheDirectory, combineName);

            return PluginLoadResult.Success(metaData);
        }
        catch (FileNotFoundException ex)
        {
            return PluginLoadResult.Fail($"Plugin file not found: {ex.FileName}", metaData.Name, ex);
        }
        catch (ReflectionTypeLoadException ex)
        {
            var loaderErrors = string.Join("; ", ex.LoaderExceptions.Select(e => e?.Message));
            return PluginLoadResult.Fail($"Type loading failed: {loaderErrors}", metaData.Name, ex);
        }
        catch (Exception ex)
        {
            return PluginLoadResult.Fail($"Plugin loading error: {ex.Message}", metaData.Name, ex);
        }
    }

    private void LoadPluginLanguageResources(string? pluginDirectory)
    {
        if (string.IsNullOrWhiteSpace(pluginDirectory))
        {
            return;
        }

        Ioc.Default.GetRequiredService<Internationalization>()
           .LoadInstalledPluginLanguages(pluginDirectory);
    }

    #endregion

    #region 安装与升级

    private bool TryValidatePackagePath(string spkgFilePath, out string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(spkgFilePath))
        {
            errorMessage = "Plugin path cannot be null or empty.";
            return false;
        }

        if (!File.Exists(spkgFilePath))
        {
            errorMessage = "Plugin file does not exist: " + spkgFilePath;
            return false;
        }

        var extension = Path.GetExtension(spkgFilePath).ToLowerInvariant();
        if (extension != Constant.PluginFileExtension)
        {
            errorMessage = "Unsupported plugin file type: " + extension + ". Expected .spkg";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private string GetTmpExtractionPath(string spkgFilePath)
    {
        var pluginName = Path.GetFileNameWithoutExtension(spkgFilePath);
        if (string.IsNullOrWhiteSpace(pluginName))
        {
            throw new InvalidOperationException("Unable to determine plugin name from package path.");
        }

        return Path.Combine(_tempExtractPath, pluginName);
    }

    // 重复导入没有产生新的升级，不能触发升级成功后的重启提示。
    internal static PluginInstallResult? GetUpgradeConflict(PluginMetaData plugin, string incomingVersion,
        Func<string, string> translate) => GetUpgradeState(plugin) switch
    {
        PluginUpgradeState.PendingRestart => PluginInstallResult.Fail(
            string.Format(translate("PluginUpgradeAlreadyStaged"), plugin.Name, incomingVersion), plugin),
        PluginUpgradeState.Invalid => PluginInstallResult.Fail(translate("PluginUpgradeStagingInvalid"), plugin),
        _ => null
    };

    private PluginInstallResult CheckSamePluginVersion(PluginMetaData existingPlugin, PluginMetaData incomingPlugin,
        Internationalization i18n)
    {
        if (!Version.TryParse(incomingPlugin.Version, out var incomingVersion))
        {
            _logger.LogTrace("无法解析插件版本: {Version}", incomingPlugin.Version);
            var message = string.Format(i18n.GetTranslation("PluginVersionParseFailed"), incomingPlugin.Version);
            return PluginInstallResult.Fail(message, existingPlugin);
        }

        if (Version.TryParse(existingPlugin.Version, out var installedVersion) && incomingVersion <= installedVersion)
        {
            _logger.LogTrace("插件版本过旧: {Name} v{Version}，当前已安装版本为 v{InstalledVersion}。",
                incomingPlugin.Name, incomingPlugin.Version, existingPlugin.Version);
            var message = string.Format(i18n.GetTranslation("PluginVersionTooOld"), incomingPlugin.Name, incomingPlugin.Version,
                existingPlugin.Version);
            return PluginInstallResult.Fail(message, existingPlugin);
        }

        _logger.LogTrace("可以选择升级到新版本(v{Version})。", incomingPlugin.Version);
        var upgradeMessage = string.Format(i18n.GetTranslation("PluginUpgradeAvailable"), incomingPlugin.Version);
        return PluginInstallResult.RequiresUpgrade(upgradeMessage, incomingPlugin, existingPlugin);
    }

    private PluginLoadResult GoonInstallPlugin(string extractPath, PluginMetaData tmpMetaData)
    {
        try
        {
            var pluginPath = MoveToPluginPath(extractPath, tmpMetaData.PluginID);

            var metaData = GetPluginMeta(pluginPath);
            if (metaData == null)
            {
                return PluginLoadResult.Fail("Failed to load plugin metadata after move", Path.GetFileName(pluginPath));
            }

            // 安装时立即验证入口，避免把无法加载的插件报告为安装成功。
            var result = LoadPluginPairFromMetaData(metaData, allowDeferred: false);

            if (result.IsSuccess)
            {
                PluginIconCache.Shared.Invalidate(metaData.IconPath);
                _logger.LogInformation($"插件加载成功: {result.PluginMetaData?.Name}");
            }
            else
            {
                // 已加载的 DLL 可能仍被占用。不能让验证失败的预装包在重启时仅凭清单重新出现。
                if (metaData.IsPrePlugin) MarkDirectoryForDeletion(pluginPath);
                _logger.LogError($"插件加载失败: {result.PluginName} - {result.ErrorMessage}");
            }

            return result;
        }
        catch (Exception ex)
        {
            return PluginLoadResult.Fail("Failed to finalize plugin installation: " + ex.Message, tmpMetaData.Name, ex);
        }
    }

    private string MoveToPluginPath(string extractPath, string pluginID)
    {
        if (!Directory.Exists(extractPath))
        {
            throw new DirectoryNotFoundException($"Extract path does not exist: {extractPath}");
        }

        var pluginName = Path.GetFileName(extractPath);
        if (string.IsNullOrEmpty(pluginName) || string.IsNullOrWhiteSpace(pluginID))
        {
            throw new InvalidOperationException("Cannot determine plugin name or plugin id from extract path");
        }

        // 根据是否为预装插件决定目标路径
        var preinstalled = Constant.PrePluginIDs.Contains(pluginID);
        var targetPath = preinstalled
            ? Path.Combine(Constant.PreinstalledDirectory, pluginName)
            : Path.Combine(DataLocation.PluginsDirectory, $"{pluginName}_{pluginID}");

        try
        {
            // 跨卷复制不能合并到已有的预装目录，否则安装失败后的清理会误伤原文件。
            if (preinstalled && Directory.Exists(targetPath))
                throw new IOException("预装插件目录已存在。");
            Helper.MoveDirectory(extractPath, targetPath);
            return targetPath;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to move plugin to target path: {ex.Message}", ex);
        }
    }

    #endregion

    #region 卸载与清理

    private void MarkDirectoryForDeletion(string? directoryPath)
    {
        if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
        {
            // 目录不存在或为空，无需标记
            return;
        }

        try
        {
            // 创建标记文件，以便在下次启动时删除
            File.Create(Path.Combine(directoryPath, Constant.NeedDelete)).Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, $"Failed to mark directory for deletion: {directoryPath}");
        }
    }

    #endregion

    #region 元数据处理

    internal List<PluginMetaData> GetAllPluginMetaData(string[] pluginDirectories)
    {
        var allPluginMetaDatas = new List<PluginMetaData>();
        foreach (var pluginDirectory in pluginDirectories)
        {
            var directories = Directory.EnumerateDirectories(pluginDirectory).ToList();
            var handledOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preservedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddPluginMetadata(string directory)
            {
                _logger.LogTrace($"Loading plugin metadata from directory: {directory}");
                var metadata = GetPluginMeta(directory);
                if (metadata != null)
                {
                    _logger.LogTrace($"Found plugin: {metadata.Name} v{metadata.Version} (ID: {metadata.PluginID})");
                    allPluginMetaDatas.Add(metadata);
                }
            }

            foreach (var stagedDirectory in directories.Where(IsUpgradeDirectory))
            {
                var originDirectory = stagedDirectory[..^Constant.NeedUpgrade.Length];
                if (Helper.ShouldDeleteDirectory(stagedDirectory))
                {
                    _logger.LogDebug($"Deleting marked staged plugin directory: {stagedDirectory}");
                    Helper.TryDeleteDirectory(stagedDirectory);
                    continue;
                }

                var originMetadata = GetPluginMeta(originDirectory);
                var upgradeState = originMetadata == null
                    ? PluginUpgradeState.Invalid
                    : GetUpgradeState(originMetadata);
                if (upgradeState != PluginUpgradeState.PendingRestart)
                {
                    if (File.Exists(Path.Combine(originDirectory, Constant.NeedDelete)))
                        preservedOrigins.Add(originDirectory);

                    _logger.LogWarning($"Skipping invalid staged plugin directory: {stagedDirectory}");
                    continue;
                }

                _logger.LogDebug($"Upgrading plugin directory: {stagedDirectory}");
                if (!Helper.TryDeleteDirectory(originDirectory))
                {
                    preservedOrigins.Add(originDirectory);
                    _logger.LogWarning($"Unable to remove the previous plugin directory: {originDirectory}");
                    continue;
                }

                try
                {
                    Directory.Move(stagedDirectory, originDirectory);
                    handledOrigins.Add(originDirectory);
                    AddPluginMetadata(originDirectory);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"Failed to promote staged plugin directory: {stagedDirectory}");
                }
            }

            foreach (var directory in directories.Where(directory =>
                         !IsUpgradeDirectory(directory) && !handledOrigins.Contains(directory)))
            {
                if (Helper.ShouldDeleteDirectory(directory) && !preservedOrigins.Contains(directory))
                {
                    _logger.LogDebug($"Deleting marked directory: {directory}");
                    Helper.TryDeleteDirectory(directory);
                    continue;
                }

                AddPluginMetadata(directory);
            }
        }

        return allPluginMetaDatas;
    }

    private static bool IsUpgradeDirectory(string directory)
        => directory.EndsWith(Constant.NeedUpgrade, StringComparison.Ordinal);

    private PluginMetaData? GetPluginMeta(string pluginDirectory) => GetPluginMeta(pluginDirectory, _logger);

    private static PluginMetaData? GetPluginMeta(string pluginDirectory, ILogger? logger)
    {
        if (!Directory.Exists(pluginDirectory))
        {
            return null;
        }

        string configPath = Path.Combine(pluginDirectory, Constant.PluginMetaFileName);
        if (!File.Exists(configPath))
        {
            logger?.LogWarning($"Plugin config file not found: {configPath}");
            return null;
        }

        try
        {
            var content = File.ReadAllText(configPath);
            if (string.IsNullOrWhiteSpace(content))
            {
                logger?.LogWarning($"Plugin config file is empty: {configPath}");
                return null;
            }

            var metaData = JsonSerializer.Deserialize<PluginMetaData>(content);
            if (metaData == null)
            {
                logger?.LogWarning($"Failed to deserialize plugin metadata: {configPath}");
                return null;
            }

            metaData.PluginDirectory = pluginDirectory;

            if (!File.Exists(metaData.ExecuteFilePath))
            {
                logger?.LogWarning($"Plugin executable file not found: {metaData.ExecuteFilePath}");
                return null;
            }

            // 仅信任实际预装目录，不能由用户插件的清单指定。
            metaData.IsPrePlugin = string.Equals(Directory.GetParent(pluginDirectory)?.FullName,
                Constant.PreinstalledDirectory, StringComparison.OrdinalIgnoreCase);

            return metaData;
        }
        catch (JsonException ex)
        {
            logger?.LogError(ex, $"Invalid JSON in plugin config {configPath}");
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, $"Error reading plugin config {configPath}");
            return null;
        }
    }

    internal static (List<PluginMetaData> UniqueList, List<PluginMetaData> DuplicateList) GetUniqueLatestPluginMeta(List<PluginMetaData> allPluginMetaDatas)
    {
        var grouped = allPluginMetaDatas
            .GroupBy(x => x.PluginID)
            .ToList();

        var uniqueList = new List<PluginMetaData>();
        var duplicateList = new List<PluginMetaData>();

        foreach (var group in grouped)
        {
            if (group.Count() == 1)
            {
                uniqueList.Add(group.First());
                continue;
            }

            // 按版本排序，取最新版本
            var sorted = group
                .OrderByDescending(Helper.GetVersionOrDefault)
                .ThenByDescending(x => x.Version, StringComparer.OrdinalIgnoreCase)
                .ToList();

            uniqueList.Add(sorted.First());
            duplicateList.AddRange(sorted.Skip(1));
        }

        return (uniqueList, duplicateList);
    }

    #endregion

    #region 日志记录

    private void LogDuplicatePlugins(List<PluginMetaData> duplicateList)
    {
        if (duplicateList.Count == 0)
        {
            return;
        }

        _logger.LogWarning($"发现 {duplicateList.Count} 个重复插件，将跳过加载:");

        foreach (var duplicate in duplicateList)
        {
            var pluginType = duplicate.IsPrePlugin ? "预装插件" : "用户插件";
            var directoryInfo = !string.IsNullOrEmpty(duplicate.PluginDirectory)
                ? $" | 目录: {Path.GetFileName(duplicate.PluginDirectory)}"
                : "";
            var authorInfo = !string.IsNullOrEmpty(duplicate.Author)
                ? $" | 作者: {duplicate.Author}"
                : "";
            var websiteInfo = !string.IsNullOrEmpty(duplicate.Website)
                ? $" | 网站: {duplicate.Website}"
                : "";

            _logger.LogWarning($"  ↳ 跳过重复插件: {duplicate.Name} v{duplicate.Version} " +
                             $"(ID: {duplicate.PluginID}) | 类型: {pluginType}" +
                             $"{authorInfo}{directoryInfo}{websiteInfo}");
        }
    }

    private void LogPluginLoadResults(List<PluginLoadResult> results)
    {
        var successful = results.Count(r => r.IsSuccess);
        var failed = results.Count(r => !r.IsSuccess);
        var total = results.Count;

        _logger.LogInformation($"插件加载完成: 总计 {total} 个插件，成功 {successful} 个，失败 {failed} 个");

        // 记录成功加载的插件详情
        var successfulPlugins = results.Where(r => r.IsSuccess && r.PluginMetaData != null).ToList();
        if (successfulPlugins.Count > 0)
        {
            _logger.LogInformation($"成功加载的插件列表:");
            foreach (var success in successfulPlugins)
            {
                var metadata = success.PluginMetaData!;
                var pluginType = metadata.IsPrePlugin ? "预装插件" : "用户插件";
                var authorInfo = !string.IsNullOrEmpty(metadata.Author)
                    ? $" | 作者: {metadata.Author}"
                    : "";
                var assemblyInfo = !string.IsNullOrEmpty(metadata.AssemblyName)
                    ? $" | 程序集: {metadata.AssemblyName}"
                    : "";

                _logger.LogInformation($"  ✓ {metadata.Name} v{metadata.Version} " +
                                     $"(ID: {metadata.PluginID}) | 类型: {pluginType}" +
                                     $"{authorInfo}{assemblyInfo}");
            }
        }

        // 记录失败的插件详情
        var failedPlugins = results.Where(r => !r.IsSuccess).ToList();
        if (failedPlugins.Count > 0)
        {
            _logger.LogError($"加载失败的插件列表:");
            foreach (var failure in failedPlugins)
            {
                var pluginName = failure.PluginName ?? "未知插件";
                var errorMessage = failure.ErrorMessage ?? "未知错误";
                var exceptionInfo = failure.Exception != null
                    ? $" | 异常类型: {failure.Exception.GetType().Name}"
                    : "";

                _logger.LogError($"  ✗ {pluginName}: {errorMessage}{exceptionInfo}");

                // 如果有内部异常，也记录下来
                if (failure.Exception?.InnerException != null)
                {
                    _logger.LogError($"    ↳ 内部异常: {failure.Exception.InnerException.Message}");
                }
            }
        }
    }

    #endregion

    #endregion
}

#region Support

public class PluginLoadResult
{
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public Exception? Exception { get; set; }
    public PluginMetaData? PluginMetaData { get; set; }
    public string? PluginName { get; set; }

    public static PluginLoadResult Success(PluginMetaData metaData) => new()
    {
        IsSuccess = true,
        PluginMetaData = metaData,
        PluginName = metaData.Name
    };

    public static PluginLoadResult Fail(string message, string? pluginName = null, Exception? ex = null) => new()
    {
        IsSuccess = false,
        ErrorMessage = message,
        PluginName = pluginName,
        Exception = ex
    };
}

public enum PluginInstallStatus
{
    Success,
    Failure,
    UpgradeRequired
}

public sealed class PluginInstallResult
{
    private PluginInstallResult(PluginInstallStatus status, PluginMetaData? newPlugin, PluginMetaData? existingPlugin, string? message)
    {
        Status = status;
        NewPlugin = newPlugin;
        ExistingPlugin = existingPlugin;
        Message = message;
    }

    public PluginInstallStatus Status { get; }
    public PluginMetaData? NewPlugin { get; }
    public PluginMetaData? ExistingPlugin { get; }
    public string? Message { get; }

    public bool Succeeded => Status == PluginInstallStatus.Success;
    public bool RequiredUpgrade => Status == PluginInstallStatus.UpgradeRequired;

    public static PluginInstallResult Success(PluginMetaData plugin)
        => new(PluginInstallStatus.Success, plugin, null, null);

    public static PluginInstallResult Fail(string message, PluginMetaData? existing = null)
        => new(PluginInstallStatus.Failure, null, existing, message);

    public static PluginInstallResult RequiresUpgrade(string message, PluginMetaData incomming, PluginMetaData existing)
        => new(PluginInstallStatus.UpgradeRequired, incomming, existing, message);
}

#endregion
