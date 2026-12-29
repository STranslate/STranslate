using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Win32;
using ObservableCollections;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using System.IO;
using System.Windows;

namespace STranslate.ViewModels.Pages;

public partial class HistoryViewModel : ObservableObject, IDisposable
{
    private const int PageSize = 20;
    private const int SearchDelayMilliseconds = 500;

    private readonly SqlService _sqlService;
    private readonly ISnackbar _snackbar;
    private readonly Internationalization _i18n;
    private readonly CancellationTokenSource _lifetime = new();

    private CancellationTokenSource? _listRequest;
    private CancellationTokenSource? _detailRequest;
    private CancellationTokenSource? _selectAllRequest;
    private CancellationTokenSource? _selectedExport;
    private List<long>? _selectedMatchIds;
    private bool _syncingSelection;
    private HistoryModel? _nextCursor;
    private bool _disposed;
    private int _selectionVersion;

    private bool CanLoadMore => !_disposed && _listRequest is null && _nextCursor is not null;

    internal Window? DialogOwner { get; set; }
    internal Task ListLoadTask { get; private set; } = Task.CompletedTask;
    internal Task DetailLoadTask { get; private set; } = Task.CompletedTask;

    [ObservableProperty] public partial string SearchText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool ExportRequestDetails { get; set; }

    /// <summary>
    /// <see href="https://blog.coldwind.top/posts/more-observable-collections/"/>
    /// </summary>
    private readonly ObservableList<HistoryModel> _items = [];

    public INotifyCollectionChangedSynchronizedViewList<HistoryModel> HistoryItems { get; }

    [ObservableProperty] public partial HistoryModel? SelectedListItem { get; set; }

    [ObservableProperty] public partial ObservableList<object> SelectedItems { get; set; } = [];

    [ObservableProperty] public partial HistoryModel? SelectedItem { get; set; }

    [ObservableProperty] public partial long TotalCount { get; set; }

    public int SelectedCount => _selectedMatchIds?.Count ?? SelectedItems.Count;
    public bool CanExportHistory => _selectAllRequest is null && SelectedCount > 0;

    public HistoryViewModel(
        SqlService sqlService,
        ISnackbar snackbar,
        Internationalization i18n)
    {
        _sqlService = sqlService;
        _snackbar = snackbar;
        _i18n = i18n;

        HistoryItems = _items.ToNotifyCollectionChanged();
        SelectedItems.CollectionChanged += OnSelectedItemsCollectionChanged;

        _ = RefreshAsync();
    }

    partial void OnSelectedListItemChanged(HistoryModel? value)
    {
        _detailRequest?.Cancel();
        SelectedItem = null;
        DetailLoadTask = !_disposed && value is not null
            ? LoadDetailAsync(value)
            : Task.CompletedTask;
    }

    private async Task LoadDetailAsync(HistoryModel summary)
    {
        using var request = _detailRequest = new CancellationTokenSource();
        try
        {
            var detail = await _sqlService.GetHistoryDetailAsync(summary.Id, request.Token);
            // 同一行也可能反复选中。按请求实例判定版本，避免旧的 A 覆盖 A → B → A 的最后一次选择。
            if (_detailRequest == request && !request.IsCancellationRequested &&
                ReferenceEquals(SelectedListItem, summary))
                SelectedItem = detail;
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            _snackbar?.ShowError(_i18n.GetTranslation("OperationFailed"));
        }
        finally
        {
            if (_detailRequest == request) _detailRequest = null;
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!_disposed) ListLoadTask = LoadPageAsync(null, debounce: true);
    }

    private void OnSelectedItemsCollectionChanged(in NotifyCollectionChangedEventArgs<object> _)
    {
        if (_syncingSelection) return;
        // 手动改选后以列表中的实际选择为准，避免继续操作不可见的记录。
        ResetMatchSelection();
        NotifySelectionChanged();
    }

    private void ResetMatchSelection()
    {
        _selectAllRequest?.Cancel();
        _selectAllRequest = null;
        _selectedMatchIds = null;
    }

    internal void OnPageUnloaded()
    {
        DialogOwner = null;
        // 设置窗口会复用页面。离开时取消尚未完成的全选，清除跨页选集和对应的列表高亮。
        if (_disposed || (_selectAllRequest is null && _selectedMatchIds is null)) return;
        ResetMatchSelection();
        SelectedListItem = null;
        SelectedItems.Clear();
    }

    private void NotifySelectionChanged()
    {
        _selectionVersion++;
        _selectedExport?.Cancel();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CanExportHistory));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SelectAllMatchesAsync()
    {
        if (_disposed || _items.Count == 0 || string.IsNullOrWhiteSpace(SearchText)) return;

        _selectAllRequest?.Cancel();
        using var request = _selectAllRequest = new CancellationTokenSource();
        NotifySelectionChanged();
        try
        {
            var ids = await _sqlService.GetMatchingHistoryIdsAsync(SearchText, request.Token);
            if (request.IsCancellationRequested || _selectAllRequest != request) return;

            _selectedMatchIds = ids;
            SelectLoadedMatches(_items, 0);
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            _snackbar?.ShowError(_i18n.GetTranslation("OperationFailed"));
        }
        finally
        {
            if (_selectAllRequest == request)
            {
                _selectAllRequest = null;
                NotifySelectionChanged();
            }
        }
    }

    // SelectedItems 只同步已加载的摘要。滚动加载下一页不会改变导出或删除的选集。
    private void SelectLoadedMatches(IEnumerable<HistoryModel> rows, int offset)
    {
        if (_selectedMatchIds is not { } ids) return;
        _syncingSelection = true;
        try
        {
            if (offset == 0) SelectedItems.Clear();
            // 通常列表与主键快照顺序一致。查询之间有增删或时间更新时，再按 ID 核对。
            SelectedItems.AddRange(rows.Where((row, index) =>
                (offset + index < ids.Count && ids[offset + index] == row.Id) || ids.Contains(row.Id)));
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() =>
        _disposed ? Task.CompletedTask : ListLoadTask = LoadPageAsync(null);

    [RelayCommand(CanExecute = nameof(CanLoadMore), AllowConcurrentExecutions = true)]
    private Task LoadMoreAsync() =>
        CanLoadMore ? ListLoadTask = LoadPageAsync(_nextCursor) : Task.CompletedTask;

    private async Task LoadPageAsync(HistoryModel? cursor, bool debounce = false)
    {
        _listRequest?.Cancel();
        using var request = _listRequest = new CancellationTokenSource();
        var token = request.Token;
        var query = SearchText;
        if (cursor is null) ClearItems();
        LoadMoreCommand.NotifyCanExecuteChanged();
        try
        {
            // 等待和实际查询共用请求版本，刷新或新输入均可立即取消防抖。
            if (debounce) await Task.Delay(SearchDelayMilliseconds, token);
            var rows = await _sqlService.GetHistoryPageAsync(query, cursor, PageSize + 1, token);
            token.ThrowIfCancellationRequested();
            var count = cursor is null ? await Task.Run(_sqlService.GetCountAsync, token) : TotalCount;
            if (_listRequest != request || token.IsCancellationRequested || SearchText != query) return;

            TotalCount = count;
            // 多取的一条仅用于判断是否还有下一页，游标保留最后一条已展示记录的原始时间。
            _nextCursor = rows.Length > PageSize ? rows[PageSize - 1] : null;
            var page = rows.Take(PageSize);
            var offset = _items.Count;
            _items.AddRange(page);
            SelectLoadedMatches(page, offset);
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            _snackbar?.ShowError(_i18n.GetTranslation("OperationFailed"));
        }
        finally
        {
            if (_listRequest == request)
            {
                _listRequest = null;
                if (!_disposed) LoadMoreCommand.NotifyCanExecuteChanged();
            }
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(HistoryModel historyModel)
    {
        if (await ConfirmDeleteAsync(1, "BatchDeleteHistoryConfirm") &&
            await DeleteRowsAsync([historyModel]) == 0 && !_disposed)
            _snackbar.ShowError(_i18n.GetTranslation("OperationFailed"));
    }

    [RelayCommand]
    private void Copy(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        ClipboardHelper.SetText(text);
        _snackbar.ShowSuccess(_i18n.GetTranslation("CopySuccess"));
    }

    [RelayCommand]
    private Task ExportHistoryAsync() => ExportItemsAsync(selectedOnly: true);

    [RelayCommand]
    private Task ExportAllHistoryAsync() => ExportItemsAsync(selectedOnly: false);

    [RelayCommand]
    private async Task DeleteSelectedHistoryAsync()
    {
        if (_disposed || _selectAllRequest is not null) return;
        if (SelectedCount == 0)
        {
            _snackbar.Show(_i18n.GetTranslation("NoHistorySelected"), Severity.Warning);
            return;
        }

        try
        {
            var result = await TryDeleteSelectedAsync(count => ConfirmDeleteAsync(count, "BatchDeleteHistoryConfirm"));
            if (!_disposed && result is { } summary) ShowBatchDeleteSummary(summary.Deleted, summary.Failed);
        }
        catch (Exception)
        {
            if (!_disposed) _snackbar.ShowError(_i18n.GetTranslation("OperationFailed"));
        }
    }

    internal async Task<(int Deleted, int Failed)?> TryDeleteSelectedAsync(Func<int, Task<bool>> confirm)
    {
        using var activity = App.BeginActivity();
        if (_disposed || !CanExportHistory) return null;
        var version = _selectionVersion;
        var ids = _selectedMatchIds;
        var rows = ids is null ? GetSelectedItems() : null;
        var count = ids?.Count ?? rows!.Count;
        if (count == 0 || !await confirm(count) || _disposed || version != _selectionVersion) return null;

        if (ids is null)
        {
            var deleted = await DeleteRowsAsync(rows!);
            return (deleted, count - deleted);
        }

        var successCount = await _sqlService.DeleteHistoryIdsAsync(ids, _lifetime.Token);
        if (!_disposed) await RefreshAsync();
        return (successCount, count - successCount);
    }

    [RelayCommand]
    private async Task DeleteAllHistoryAsync()
    {
        if (_disposed) return;
        try
        {
            var totalCount = await Task.Run(_sqlService.GetCountAsync, _lifetime.Token);
            if (_disposed) return;
            if (totalCount <= 0)
            {
                _snackbar.Show(_i18n.GetTranslation("NoHistorySelected"), Severity.Warning);
                return;
            }

            if (!await ConfirmDeleteAsync(totalCount, "DeleteAllHistoryConfirm")) return;
            var success = await _sqlService.DeleteAllDataAsync();
            if (_disposed) return;
            if (!success)
            {
                _snackbar.ShowError(_i18n.GetTranslation("OperationFailed"));
                return;
            }

            _listRequest?.Cancel();
            ClearItems();
            TotalCount = 0;
            LoadMoreCommand.NotifyCanExecuteChanged();
            _snackbar.ShowSuccess(string.Format(_i18n.GetTranslation("BatchDeleteHistoryResult"), totalCount, 0));
        }
        catch (Exception)
        {
            if (!_disposed) _snackbar.ShowError(_i18n.GetTranslation("OperationFailed"));
        }
    }

    private async Task ExportItemsAsync(bool selectedOnly)
    {
        try
        {
            var exported = await TryExportAsync(selectedOnly, ChooseExportPath);
            if (_disposed || exported is null) return;
            if (exported.Value)
                _snackbar.ShowSuccess(_i18n.GetTranslation("ExportSuccess"));
            else
                _snackbar.Show(_i18n.GetTranslation("NoHistorySelected"), Severity.Warning);
        }
        catch (InvalidDataException)
        {
            if (!_disposed) _snackbar.ShowError(_i18n.GetTranslation("ExportFailed"));
        }
        catch (Exception ex)
        {
            if (!_disposed) _snackbar.ShowError($"{_i18n.GetTranslation("ExportFailed")}: {ex.Message}");
        }
    }

    private string? ChooseExportPath()
    {
        var dialog = new SaveFileDialog
        {
            Title = _i18n.GetTranslation("SaveAs"),
            Filter = "CSV Files (*.csv)|*.csv",
            DefaultExt = ".csv",
            FileName = $"stranslate_history_{DateTime.Now:yyyyMMddHHmmss}.csv",
            DefaultDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            AddToRecent = true
        };
        return dialog.ShowDialog(DialogOwner) == true ? dialog.FileName : null;
    }

    // null 表示取消，false 表示没有可导出的记录。
    internal async Task<bool?> TryExportAsync(bool selectedOnly, Func<string?> choosePath)
    {
        using var activity = App.BeginActivity();
        if (_disposed || (selectedOnly && _selectAllRequest is not null)) return null;
        if (selectedOnly && !CanExportHistory) return false;
        var version = _selectionVersion;
        var path = choosePath();
        if (path is null || _disposed || (selectedOnly && version != _selectionVersion)) return null;

        IReadOnlyList<long>? ids = selectedOnly
            ? _selectedMatchIds ?? SelectedItems.OfType<HistoryModel>().Select(row => row.Id).Distinct().ToList()
            : null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (selectedOnly) _selectedExport = request;
        try
        {
            var exported = await ExportToFileAsync(path, ids, ExportRequestDetails, request.Token);
            if (selectedOnly && exported && !_disposed && version == _selectionVersion)
            {
                _selectedExport = null;
                SelectedItems.Clear();
            }
            return exported;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (_selectedExport == request) _selectedExport = null;
        }
    }

    internal virtual Task<bool> ExportToFileAsync(string path, IReadOnlyList<long>? ids,
        bool includeRequestDetails, CancellationToken token)
    {
        // 在 UI 线程一次取齐语言资源，后台写入期间不再访问 WPF，也不会混用两套界面语言。
        var names = Enum.GetNames<LangEnum>().ToDictionary(code => code, GetLanguageDisplayName);
        string Resolve(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return string.Empty;
            return names.TryGetValue(code, out var name) ? name : _i18n.MissingTranslation($"LangEnum{code}");
        }
        return HistoryCsvHelper.ExportAsync(_sqlService, path, ids, Resolve, includeRequestDetails, token);
    }

    private string GetLanguageDisplayName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return string.Empty;

        var key = $"LangEnum{code}";
        var translated = _i18n.GetTranslation(key);
        return string.IsNullOrWhiteSpace(translated) || string.Equals(translated, key, StringComparison.Ordinal)
            ? code
            : translated;
    }

    private async Task<bool> ConfirmDeleteAsync(long count, string translationKey)
    {
        if (_disposed || DialogOwner is not { } owner) return false;
        var result = await new ContentDialog
        {
            Title = _i18n.GetTranslation("Prompt"),
            CloseButtonText = _i18n.GetTranslation("Cancel"),
            PrimaryButtonText = _i18n.GetTranslation("Confirm"),
            DefaultButton = ContentDialogButton.Primary,
            Content = string.Format(_i18n.GetTranslation(translationKey), count),
        }.ShowAsync(owner);
        return !_disposed && result == ContentDialogResult.Primary;
    }

    internal async Task<int> DeleteRowsAsync(IReadOnlyList<HistoryModel> rows)
    {
        var deleted = 0;
        foreach (var row in rows)
        {
            if (_disposed) break;
            try
            {
                if (!await _sqlService.DeleteDataAsync(row)) continue;
            }
            catch (Exception)
            {
                // 失败的记录仍留在列表，由调用方汇总提示。
                continue;
            }

            if (_disposed) break;
            deleted++;
            if (SelectedListItem?.Id == row.Id) SelectedListItem = null;
            _items.Remove(row);
            SelectedItems.Remove(row);
            TotalCount = Math.Max(0, TotalCount - 1);
        }

        // 删除后不能接受删除前启动的查询。整页被删空时，即使无法滚动也要补入下一页。
        if (deleted > 0 && !_disposed &&
            (_listRequest is not null || (_items.Count == 0 && _nextCursor is not null)))
        {
            ListLoadTask = LoadPageAsync(_nextCursor);
            await ListLoadTask;
        }

        return deleted;
    }

    private void ShowBatchDeleteSummary(int successCount, int failCount)
    {
        var message = string.Format(_i18n.GetTranslation("BatchDeleteHistoryResult"), successCount, failCount);

        if (successCount > 0 && failCount == 0)
            _snackbar.ShowSuccess(message);
        else if (successCount > 0)
            _snackbar.Show(message, Severity.Warning);
        else
            _snackbar.ShowError(message);
    }

    private List<HistoryModel> GetSelectedItems()
    {
        return SelectedItems
            .OfType<HistoryModel>()
            .DistinctBy(h => h.Id)
            .ToList();
    }

    private void ClearItems()
    {
        ResetMatchSelection();
        _nextCursor = null;
        SelectedListItem = null;
        _items.Clear();
        SelectedItems.Clear();
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        _disposed = true;
        if (disposing)
        {
            _listRequest?.Cancel();
            _detailRequest?.Cancel();
            ResetMatchSelection();
            _lifetime.Cancel();
            _lifetime.Dispose();
            DialogOwner = null;
            SelectedItem = null;
            SelectedItems.CollectionChanged -= OnSelectedItemsCollectionChanged;
        }
    }
}
