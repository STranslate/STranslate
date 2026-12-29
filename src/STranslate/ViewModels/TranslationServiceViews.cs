using STranslate.Plugin;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Threading;

namespace STranslate.ViewModels;

/// <summary>
/// 按服务实例同步主窗口的两份列表。翻译和设置继续使用完整集合，移动服务时保留已有容器。
/// </summary>
internal sealed class TranslationServiceViews : IDisposable
{
    private readonly ObservableCollection<Service> _source;
    private readonly ObservableCollection<Service> _rows = [];
    private readonly ObservableCollection<Service> _pins = [];
    private readonly Dictionary<Service, ObservableCollection<Service>?> _membership = new(ReferenceEqualityComparer.Instance);
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public ReadOnlyObservableCollection<Service> Results { get; }
    public ReadOnlyObservableCollection<Service> Pinned { get; }

    public TranslationServiceViews(ObservableCollection<Service> source)
    {
        _source = source;
        Results = new(_rows);
        Pinned = new(_pins);
        foreach (var service in source) Add(service, append: true);
        source.CollectionChanged += OnCollectionChanged;
    }

    private ObservableCollection<Service>? Target(Service service)
    {
        if (!service.IsEnabled) return null;
        return service.Options is { ExecMode: ExecutionMode.Pinned, TemporaryDisplay: false } ? _pins : _rows;
    }

    private void Add(Service service, bool append = false)
    {
        var target = Target(service);
        _membership.Add(service, target);
        service.PropertyChanged += OnServiceChanged;
        target?.Insert(append ? target.Count : Position(service, target), service);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            Clear();
            foreach (var service in _source) Add(service, append: true);
            return;
        }
        if (e.Action == NotifyCollectionChangedAction.Move)
        {
            var service = _source[e.NewStartingIndex];
            if (_membership[service] is not { } list) return;
            var from = list.IndexOf(service);
            var to = Position(service, list);
            if (from != to) list.Move(from, to);
            return;
        }
        if (e.OldItems != null)
            foreach (Service service in e.OldItems)
            {
                service.PropertyChanged -= OnServiceChanged;
                if (_membership.Remove(service, out var previous)) previous?.Remove(service);
            }
        if (e.NewItems != null)
            foreach (Service service in e.NewItems) Add(service);
    }

    private void OnServiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Service 会转发 TranslationOptions 的属性变更，也允许整体替换 Options。
        if (sender is not Service service || e.PropertyName is not (null or "" or nameof(Service.IsEnabled)
            or nameof(Service.Options) or nameof(TranslationOptions.ExecMode) or nameof(TranslationOptions.TemporaryDisplay)))
            return;
        if (_dispatcher.CheckAccess()) Update(service);
        else _dispatcher.InvokeAsync(() => Update(service), DispatcherPriority.DataBind);
    }

    private void Update(Service service)
    {
        if (!_membership.TryGetValue(service, out var previous)) return;
        var target = Target(service);
        if (previous == target) return;
        previous?.Remove(service);
        _membership[service] = target;
        target?.Insert(Position(service, target), service);
    }

    private int Position(Service service, ObservableCollection<Service> target)
    {
        // 同一轮中可能先改模式再排序。按已经加入目标列表的前序服务计算位置，避免重复插入。
        var index = 0;
        foreach (var preceding in _source)
        {
            if (ReferenceEquals(preceding, service)) break;
            if (_membership.TryGetValue(preceding, out var list) && list == target) index++;
        }
        return index;
    }

    private void Clear()
    {
        foreach (var service in _membership.Keys) service.PropertyChanged -= OnServiceChanged;
        _membership.Clear();
        _rows.Clear();
        _pins.Clear();
    }

    public void Dispose()
    {
        _source.CollectionChanged -= OnCollectionChanged;
        Clear();
    }
}
