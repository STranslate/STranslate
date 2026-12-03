using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;

namespace STranslate.Plugin.ModelSelection;

/// <summary>管理单个服务的手动模型历史、远程候选和可取消的获取命令。</summary>
public sealed partial class ModelPicker : ObservableObject, IDisposable
{
    private readonly List<string> _history;
    private readonly Action<string> _save;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ModelChoice>>> _fetch;
    private readonly Func<string, string> _message;
    private INotifyPropertyChanged? _source;
    private IReadOnlyList<ModelChoice> _remote = [];
    private bool _disposed;

    /// <summary>将当前设置连接到供应商目录，保存回调负责持久化选中的 ID 和传入的历史列表。</summary>
    public ModelPicker(IPluginContext context, ModelCatalogProvider provider, Func<ModelCatalogRequest> request,
        string? model, List<string> history, Action<string> save)
        : this(model ?? string.Empty, history, save, token => provider(context.HttpService, request(), token),
            key => context.GetTranslation("ModelSelection_" + key)) { }

    /// <summary>为设置页创建选择器，跟踪 ViewModel 的 Url 和 ApiKey，释放时解除订阅。</summary>
    public static ModelPicker ForSettings(INotifyPropertyChanged source,
        IPluginContext context, ModelCatalogProvider provider, Func<ModelCatalogRequest> request,
        string? model, List<string> history, Action<string> save)
    {
        var picker = new ModelPicker(context, provider, request, model, history, save) { _source = source };
        source.PropertyChanged += picker.OnSourceChanged;
        return picker;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or "Url" or "ApiKey")
            ResetSource();
    }

    /// <summary>创建使用此实例的设置控件。</summary>
    public System.Windows.Controls.Control CreateView() => new ModelPickerControl { DataContext = this };

    internal ModelPicker(string model, List<string> history, Action<string> save,
        Func<CancellationToken, Task<IReadOnlyList<ModelChoice>>> fetch, Func<string, string> message)
    {
        Model = model ?? string.Empty;
        _history = history;
        _save = save;
        _fetch = fetch;
        _message = message;
        UpdateChoices();
    }

    /// <summary>当前已提交的模型 ID。</summary>
    [ObservableProperty] public partial string Model { get; private set; }
    /// <summary>显示的远程候选和手动历史。</summary>
    [ObservableProperty] public partial IReadOnlyList<ModelChoice> Models { get; private set; } = [];
    /// <summary>当前服务保存在历史或当前选择中的模型 ID。</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeleteModelCommand))]
    public partial IReadOnlySet<string> SavedModelIds { get; private set; } = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>上一次目录请求的本地化状态。</summary>
    [ObservableProperty] public partial string ModelListStatus { get; private set; } = string.Empty;

    private void UpdateChoices()
    {
        var localIds = _history.Append(Model).Where(id => !string.IsNullOrWhiteSpace(id));
        var saved = localIds.ToHashSet(StringComparer.Ordinal);
        if (!saved.SetEquals(SavedModelIds)) SavedModelIds = saved;

        var choices = _remote.Concat(localIds.Select(id => new ModelChoice(id)))
            .DistinctBy(choice => choice.Id, StringComparer.Ordinal).ToArray();
        // 仅保存状态改变时保留原来的列表，避免打断 ComboBox 正在提交的选择。
        if (!Models.SequenceEqual(choices)) Models = choices;
    }

    [RelayCommand(IncludeCancelCommand = true, AllowConcurrentExecutions = true)]
    private async Task RefreshModelsAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;
        try
        {
            var choices = await _fetch(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _remote = choices.DistinctBy(choice => choice.Id, StringComparer.Ordinal)
                .OrderBy(choice => choice.Id, StringComparer.Ordinal).ToArray();
            UpdateChoices();
            ModelListStatus = _remote.Count == 0 ? _message("ModelsUnavailable")
                : string.Format(_message("ModelsLoaded"), _remote.Count);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ModelListStatus = ex switch
            {
                HttpRequestException { StatusCode: { } status } => $"{_message("ModelsUnavailable")} (HTTP {(int)status})",
                JsonException => _message("ModelsInvalidResponse"),
                OperationCanceledException or TimeoutException => _message("ModelsTimeout"),
                _ => _message("ModelsRequestFailed")
            };
        }
    }

    /// <summary>地址或凭据改变后取消旧请求并清除远程候选。</summary>
    public void ResetSource()
    {
        RefreshModelsCommand.Cancel();
        _remote = [];
        ModelListStatus = string.Empty;
        UpdateChoices();
    }

    /// <summary>提交手动输入或选中的模型 ID。</summary>
    public void CommitModel(string text)
    {
        if (_disposed) return;
        var id = text.Trim();
        var added = id.Length > 0 && !_history.Contains(id, StringComparer.Ordinal);
        if (!added && Model == id) return;
        if (added) _history.Add(id);
        Model = id;
        UpdateChoices();
        _save(id);
    }

    private bool CanDeleteModel(ModelChoice? choice) => !_disposed && choice is not null && SavedModelIds.Contains(choice.Id);

    [RelayCommand(CanExecute = nameof(CanDeleteModel))]
    private void DeleteModel(ModelChoice? choice)
    {
        if (choice is null || !CanDeleteModel(choice)) return;
        _history.RemoveAll(id => id == choice.Id);
        var selected = Model == choice.Id;
        if (selected)
            Model = _history.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) ?? string.Empty;
        UpdateChoices();
        _save(Model);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_source is not null)
            _source.PropertyChanged -= OnSourceChanged;
        RefreshModelsCommand.Cancel();
    }
}
