using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Windows;

namespace STranslate.Plugin;

/// <summary>
/// 服务实例 - 插件的运行时实例，包含具体的配置和状态
/// </summary>
public partial class Service : ObservableObject, IDisposable
{
    private readonly Lock _lifecycle = new();
    private Lazy<bool>? _attempt;
    private volatile IPlugin? _plugin;
    private IPluginContext? _context;
    private volatile bool _disposed;

    internal Func<Service, (IPlugin Plugin, IPluginContext Context)>? RuntimeFactory { get; init; }
    internal Action<Service>? DeleteSettings { get; init; }
    internal ILogger? Logger { get; init; }

    /// <summary>
    /// 服务实例唯一标识符
    /// </summary>
    public string ServiceID { get; internal set; } = string.Empty;

    /// <summary>
    /// 插件元数据引用
    /// </summary>
    public PluginMetaData MetaData { get; internal set; } = null!;

    /// <summary>
    /// 插件实例。宿主恢复的服务在首次访问时创建并初始化。
    /// </summary>
    public IPlugin Plugin
    {
        get
        {
            if (_plugin is { } plugin) return plugin;
            Initialize();
            return _plugin ?? throw new ObjectDisposedException(nameof(Service));
        }
        set => _plugin = value;
    }

    /// <summary>
    /// 插件上下文
    /// </summary>
    public IPluginContext Context
    {
        get
        {
            if (_plugin == null && RuntimeFactory != null) Initialize();
            return _context!;
        }
        internal set => _context = value;
    }

    /// <summary>只读取已经发布或直接注入的插件，供界面绑定，不触发初始化。</summary>
    [JsonIgnore]
    public IPlugin? InitializedPlugin => _plugin;

    /// <summary>上次初始化是否失败。再次访问插件时允许重试。</summary>
    [JsonIgnore]
    public bool InitializationFailed { get; private set => SetProperty(ref field, value); }

    /// <summary>根据插件类型查询接口支持情况，不触发初始化。</summary>
    public bool Supports<T>() where T : class => _plugin is { } plugin
        ? plugin is T
        : typeof(T).IsAssignableFrom(MetaData?.PluginType);

    /// <summary>
    /// 显示名称（可自定义）
    /// </summary>
    public string DisplayName
    {
        get => string.IsNullOrEmpty(field) ? MetaData.Name : field;
        set => SetProperty(ref field, value);
    }

    /// <summary>
    /// 服务自定义图标绝对路径（为空时回退到插件默认图标）
    /// </summary>
    public string IconPath
    {
        get => string.IsNullOrEmpty(field) ? MetaData.IconPath : field;
        // 不使用 SetProperty：图标文件可能在路径不变时被覆盖（同扩展名替换），
        // 需要始终触发通知让 UI 重新加载。
        set
        {
            field = value;
            OnPropertyChanged(nameof(IconPath));
        }
    }

    /// <summary>
    /// 是否已初始化
    /// </summary>
    public bool IsInitialized { get; private set; }

    /// <summary>
    /// 是否启用
    /// </summary>
    [ObservableProperty] public partial bool IsEnabled { get; set; } = true;

    /// <summary>
    /// 特殊配置
    /// * 后续可根据需要通过泛型扩展成不同类型的配置
    /// </summary>
    [ObservableProperty] public partial TranslationOptions? Options { get; set; }

    partial void OnOptionsChanged(TranslationOptions? oldValue, TranslationOptions? newValue)
    {
        if (oldValue != null)
        {
            oldValue.PropertyChanged -= OnOptionsPropertyChanged;
        }

        if (newValue != null)
        {
            newValue.PropertyChanged += OnOptionsPropertyChanged;
        }
    }

    /// <summary>
    /// 将来自Options的属性变更通知冒泡到Service的订阅者
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void OnOptionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
        => OnPropertyChanged(e);

    /// <summary>
    /// 初始化服务实例
    /// </summary>
    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsInitialized) return;

        // 并发请求共用一次尝试（包括失败）。先切到 WPF 线程，再进入 Lazy 和生命周期锁，
        // 避免 UI 同时访问时等待持锁的工作线程。无 WPF 宿主时由首个调用者执行。
        var attempt = LazyInitializer.EnsureInitialized(ref _attempt, () => new Lazy<bool>(InitializeCore));
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            dispatcher.Invoke(() => attempt.Value);
        else
            _ = attempt.Value;
    }

    /// <summary>确保插件可用。直接注入的实例可立即使用，初始化失败会记录日志并返回 false。</summary>
    public bool TryInitialize()
    {
        if (_plugin != null) return true;
        try
        {
            Initialize();
            return _plugin != null;
        }
        catch (Exception ex)
        {
            Logger?.LogError(ex, "初始化服务 {ServiceID}（{PluginID}）失败。", ServiceID, MetaData?.PluginID);
            return false;
        }
    }

    private bool InitializeCore()
    {
        lock (_lifecycle)
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (IsInitialized) return true;

                if (_plugin != null)
                    _plugin.Init(_context!);
                else
                {
                    var create = RuntimeFactory ?? throw new InvalidOperationException("服务未指定插件或初始化工厂。");
                    var runtime = create(this);
                    // 插件初始化期间可能打开模态窗口，嵌套的消息循环允许用户删除服务。
                    if (_disposed)
                    {
                        DisposeRuntime(runtime.Plugin, runtime.Context);
                        throw new ObjectDisposedException(nameof(Service));
                    }
                    _context = runtime.Context;
                    _plugin = runtime.Plugin;
                }
                IsInitialized = true;
                InitializationFailed = false;
                OnPropertyChanged(nameof(InitializedPlugin));
                return true;
            }
            catch
            {
                if (!_disposed && !IsInitialized) InitializationFailed = true;
                throw;
            }
            finally
            {
                Volatile.Write(ref _attempt, null);
            }
        }
    }

    /// <summary>
    /// 字符串转换
    /// </summary>
    /// <returns></returns>
    public override string ToString() => DisplayName;

    /// <summary>
    /// 为了兼容现有代码，保持与 PluginPair 相同的 Equals 和 GetHashCode 逻辑
    /// </summary>
    /// <param name="obj"></param>
    /// <returns></returns>
    public override bool Equals(object? obj) =>
        obj is Service service &&
        service.MetaData.PluginID == MetaData.PluginID &&
        service.ServiceID == ServiceID;

    /// <summary>
    /// 获取哈希值
    /// </summary>
    /// <returns></returns>
    public override int GetHashCode() => HashCode.Combine(MetaData.PluginID, ServiceID);

    /// <summary>
    /// 释放
    /// </summary>
    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _disposed = true;
            Options?.PropertyChanged -= OnOptionsPropertyChanged;

            var plugin = _plugin;
            var context = _context;
            _plugin = null;
            _context = null;
            IsInitialized = false;
            DisposeRuntime(plugin, context);
        }

        GC.SuppressFinalize(this);
    }

    private void DisposeRuntime(IPlugin? plugin, IPluginContext? context)
    {
        try
        {
            plugin?.Dispose();
        }
        catch (Exception ex) when (Logger != null)
        {
            Logger.LogWarning(ex, "释放服务 {ServiceID} 的插件时发生异常。", ServiceID);
        }
        finally
        {
            if (context != null) context.Dispose();
            else DeleteSettings?.Invoke(this);
        }
    }
}

public partial class TranslationOptions : ObservableObject
{
    [ObservableProperty] public partial ExecutionMode ExecMode { get; set; } = ExecutionMode.Automatic;
    [ObservableProperty]
    [JsonIgnore]
    public partial bool TemporaryDisplay { get; set; } = false;
    [ObservableProperty] public partial bool AutoBackTranslation { get; set; } = false;
}

/// <summary>
/// 翻译执行模式
/// </summary>
public enum ExecutionMode
{
    /// <summary>
    /// 自动执行（默认）
    /// </summary>
    Automatic,

    /// <summary>
    /// 手动执行
    /// </summary>
    Manual,

    /// <summary>
    /// 钉住
    /// * 不显示在列表中
    /// * 手动执行
    /// </summary>
    Pinned,
}
