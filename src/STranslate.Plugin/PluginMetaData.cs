using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace STranslate.Plugin;

/// <summary>
/// 表示插件的元数据，包括插件的标识、名称、作者、版本、描述、网站、执行文件路径、图标路径等信息。
/// </summary>
public partial class PluginMetaData : ObservableObject
{
    /// <summary>
    /// 插件唯一标识符。
    /// </summary>
    public string PluginID { get; set; } = string.Empty;

    /// <summary>
    /// 插件名称。
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>
    /// 插件作者。
    /// </summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>
    /// 插件版本号。
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 插件描述信息。
    /// </summary>
    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    /// <summary>
    /// 插件官方网站。
    /// </summary>
    public string Website { get; set; } = string.Empty;

    /// <summary>
    /// 插件执行文件的完整路径。
    /// </summary>
    public string ExecuteFilePath { get; private set; } = string.Empty;

    /// <summary>
    /// 插件执行文件名。
    /// </summary>
    public string ExecuteFileName { get; set; } = string.Empty;

    /// <summary>
    /// 插件程序集名称。
    /// </summary>
    [JsonIgnore]
    public string AssemblyName { get; internal set; } = string.Empty;

    /// <summary>
    /// 插件的实际入口类型。预装插件可能在第一次读取时加载程序集。
    /// </summary>
    [JsonIgnore]
    public Type? PluginType
    {
        get => _deferredType?.Resolve() ?? _pluginType;
        internal set
        {
            _deferredType = null;
            _pluginType = value;
        }
    }

    private Type? _pluginType;
    private DeferredPluginType? _deferredType;

    // 容忍旧插件中同名但格式不同的字段，无法识别时仍使用反射。
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal JsonElement PluginInterfaces { get; set; }

    private static readonly Type[] ServiceInterfaces =
    [
        typeof(ITranslatePlugin), typeof(IDictionaryPlugin), typeof(IOcrPlugin),
        typeof(ITtsPlugin), typeof(IVocabularyPlugin)
    ];

    private static readonly Type[] KnownInterfaces = [.. ServiceInterfaces, typeof(ILlm), typeof(ISharedPromptPlugin)];

    internal bool TryDeferPluginType(Func<Type> loadType)
    {
        if (!IsPrePlugin || PluginInterfaces.ValueKind != JsonValueKind.Array ||
            PluginInterfaces.GetArrayLength() > KnownInterfaces.Length)
            return false;

        var interfaces = new HashSet<Type>();
        foreach (var item in PluginInterfaces.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
            var name = item.GetString();
            var type = Array.Find(KnownInterfaces, t => t.Name == name);
            if (type == null || !interfaces.Add(type)) return false;
        }

        if (!interfaces.Overlaps(ServiceInterfaces)) return false;
        _deferredType = new DeferredPluginType(interfaces, loadType);
        return true;
    }

    /// <summary>已声明的业务接口可直接查询，其他类型仍按实际插件类型判断。</summary>
    public bool Supports<T>()
    {
        if (_deferredType != null)
        {
            if (typeof(T).IsAssignableFrom(typeof(IPlugin))) return true;
            if (KnownInterfaces.Contains(typeof(T))) return _deferredType.Supports(typeof(T));
        }

        return typeof(T).IsAssignableFrom(PluginType);
    }

    // 同一插件的所有服务副本共享一个入口类型，只缓存成功结果，允许修复依赖后重试。
    private sealed class DeferredPluginType(HashSet<Type> interfaces, Func<Type> loadType)
    {
        private readonly Lock _gate = new();
        private Type? _resolved;

        internal bool Supports(Type type) => interfaces.Contains(type);

        internal Type Resolve()
        {
            lock (_gate)
            {
                if (_resolved != null) return _resolved;
                var type = loadType();
                foreach (var contract in KnownInterfaces)
                {
                    if (contract.IsAssignableFrom(type) != interfaces.Contains(contract))
                        throw new InvalidDataException($"插件 {type.FullName} 的接口 {contract.Name} 与 plugin.json 声明不符。");
                }

                return _resolved = type;
            }
        }
    }

    private string _pluginDirectory = string.Empty;

    /// <summary>
    /// 插件源目录。
    /// </summary>
    public string PluginDirectory
    {
        get => _pluginDirectory;
        internal set
        {
            _pluginDirectory = value;
            ExecuteFilePath = Path.Combine(value, ExecuteFileName);
            IconPath = Path.Combine(value, IconPath);
        }
    }

    /// <summary>
    /// 插件图标路径。
    /// </summary>
    public string IconPath { get; set; } = string.Empty;

    /// <summary>
    /// 是否为预装插件
    /// </summary>
    public bool IsPrePlugin { get; set; } = false;

    /// <summary>
    /// 创建插件实例
    /// </summary>
    /// <returns>新的插件实例</returns>
    /// <exception cref="InvalidOperationException"></exception>
    public IPlugin CreatePluginService()
    {
        var type = PluginType ?? throw new InvalidOperationException($"Plugin type not loaded for {Name}");

        return Activator.CreateInstance(type) is not IPlugin plugin
            ? throw new InvalidOperationException($"Failed to create plugin instance for {Name}")
            : plugin;
    }

    /// <summary>
    /// 插件设置目录路径（未验证），用于存储插件设置文件和数据文件。
    /// 插件删除时，用户可选择是否保留该目录。
    /// </summary>
    public string PluginSettingsDirectoryPath { get; internal set; } = string.Empty;

    /// <summary>
    /// 插件缓存目录路径（未验证），用于存储缓存文件。
    /// 插件删除时，该目录会被删除。
    /// </summary>
    public string PluginCacheDirectoryPath { get; internal set; } = string.Empty;

    /// <summary>
    /// 将 <see cref="PluginMetaData"/> 转换为字符串，返回插件名称。
    /// </summary>
    /// <returns>插件名称字符串。</returns>
    public override string ToString() => Name;

    /// <summary>
    /// 创建当前插件元数据实例的副本。
    /// </summary>
    /// <returns>当前插件元数据的副本。</returns>
    public PluginMetaData Clone() => new()
    {
        PluginID = PluginID,
        Name = Name,
        Author = Author,
        Version = Version,
        Description = Description,
        Website = Website,
        ExecuteFileName = ExecuteFileName,
        AssemblyName = AssemblyName,
        _pluginType = _pluginType,
        _deferredType = _deferredType,
        PluginInterfaces = PluginInterfaces,
        IconPath = IconPath,
        IsPrePlugin = IsPrePlugin,
        PluginSettingsDirectoryPath = PluginSettingsDirectoryPath,
        PluginCacheDirectoryPath = PluginCacheDirectoryPath,
        PluginDirectory = PluginDirectory // 最后设置，因为它会影响其他路径属性
    };
}
