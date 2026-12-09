using CommunityToolkit.Mvvm.Input;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using STranslate.Services;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace STranslate.ViewModels.Pages;

public partial class GeneralViewModel : SearchViewModelBase
{
    public GeneralViewModel(
        Settings settings,
        DataProvider dataProvider,
        Internationalization i18n,
        TextPreprocessingService textPreprocessingService) : base(i18n, "General_")
    {
        Settings = settings;
        DataProvider = dataProvider;
        Languages = i18n.LoadAvailableLanguages();
        _textPreprocessingService = textPreprocessingService;
        _i18n = i18n;
        _preprocessingLanguageChanged = () => OnPropertyChanged(nameof(TextPreprocessingStatus));
        _i18n.OnLanguageChanged += _preprocessingLanguageChanged;

        InitializeMainHeaderActions();

        VisibleHeaderActions.CollectionChanged += OnMainHeaderActionsChanged;
        AvailableHeaderActions.CollectionChanged += OnMainHeaderActionsChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    private bool _isSyncingMainHeaderActions;
    private bool _isMainHeaderSyncPending;
    private readonly TextPreprocessingService _textPreprocessingService;
    private readonly Internationalization _i18n;
    private readonly Action _preprocessingLanguageChanged;

    public string TextPreprocessingStatus => Settings.TextPreprocessing is { InvalidConfiguration: not null }
        ? _i18n.GetTranslation("TranslatePreprocessingInvalidConfiguration")
        : Settings.TextPreprocessing is { IsEnabled: true } configuration
            ? string.Format(_i18n.GetTranslation("General_TextPreprocessingStatusEnabled"), configuration.Rules.Count(rule => rule.IsEnabled))
            : _i18n.GetTranslation("General_TextPreprocessingStatusDisabled");

    [RelayCommand]
    private async Task EditFavoriteLanguagesAsync(FrameworkElement element)
    {
        if (Window.GetWindow(element) is not { } owner) return;
        var dialog = new Controls.FavoriteLanguagesDialog(DataProvider.LangEnums, Settings.FavoriteLanguages);
        if (await dialog.ShowAsync(owner) == iNKORE.UI.WPF.Modern.Controls.ContentDialogResult.Primary)
            Settings.FavoriteLanguages = dialog.SelectedLanguages;
    }

    [RelayCommand]
    private async Task EditTextPreprocessingAsync(FrameworkElement element)
    {
        if (Window.GetWindow(element) is not { } owner) return;
        using var draft = new TextPreprocessingEditViewModel(Settings, _textPreprocessingService, _i18n.GetTranslation);
        await new Controls.TextPreprocessingDialog(draft).ShowAsync(owner);
    }

    public ObservableCollection<string> VisibleHeaderActions { get; } = [];

    public ObservableCollection<string> AvailableHeaderActions { get; } = [];

    [RelayCommand]
    private void ResetFontFamily() => Settings.FontFamily = Win32Helper.GetSystemDefaultFont();

    [RelayCommand]
    private void ResetAutoTransDelay() => Settings.AutoTranslateDelayMs = 500;

    [RelayCommand]
    private void ResetFontSize() => Settings.FontSize = 14;

    [RelayCommand]
    private void ResetMainWindowMaxHeightRatio() => Settings.MainWindowMaxHeightRatio = 0.85;

    [RelayCommand]
    private void ShowAllHeaderActions()
    {
        _isSyncingMainHeaderActions = true;
        try
        {
            ReplaceItems(VisibleHeaderActions, MainHeaderActions.DefaultOrder);
            ReplaceItems(AvailableHeaderActions, []);
        }
        finally
        {
            _isSyncingMainHeaderActions = false;
        }

        SyncMainHeaderActions();
    }

    [RelayCommand]
    private void HideAllHeaderActions()
    {
        _isSyncingMainHeaderActions = true;
        try
        {
            ReplaceItems(VisibleHeaderActions, []);
            ReplaceItems(AvailableHeaderActions, MainHeaderActions.DefaultOrder);
        }
        finally
        {
            _isSyncingMainHeaderActions = false;
        }

        SyncMainHeaderActions();
    }

    public List<int> ScreenNumbers
    {
        get
        {
            var screens = MonitorInfo.GetDisplayMonitors();
            var screenNumbers = new List<int>();
            for (int i = 1; i <= screens.Count; i++)
            {
                screenNumbers.Add(i);
            }

            return screenNumbers;
        }
    }
    public Settings Settings { get; }
    public DataProvider DataProvider { get; }

    public List<I18nPair> Languages { get; }

    public bool IsTextSeparatorMouseSelectionScopeEnabled
    {
        get => IsTextSeparatorScopeEnabled(TextSeparatorHandleScope.MouseSelection);
        set => SetTextSeparatorScope(TextSeparatorHandleScope.MouseSelection, value);
    }

    public bool IsTextSeparatorCrosswordScopeEnabled
    {
        get => IsTextSeparatorScopeEnabled(TextSeparatorHandleScope.Crossword);
        set => SetTextSeparatorScope(TextSeparatorHandleScope.Crossword, value);
    }

    public bool IsTextSeparatorIncrementalScopeEnabled
    {
        get => IsTextSeparatorScopeEnabled(TextSeparatorHandleScope.Incremental);
        set => SetTextSeparatorScope(TextSeparatorHandleScope.Incremental, value);
    }

    public bool IsTextSeparatorClipboardMonitorScopeEnabled
    {
        get => IsTextSeparatorScopeEnabled(TextSeparatorHandleScope.ClipboardMonitor);
        set => SetTextSeparatorScope(TextSeparatorHandleScope.ClipboardMonitor, value);
    }

    public bool IsTextSeparatorScreenshotTranslateScopeEnabled
    {
        get => IsTextSeparatorScopeEnabled(TextSeparatorHandleScope.ScreenshotTranslate);
        set => SetTextSeparatorScope(TextSeparatorHandleScope.ScreenshotTranslate, value);
    }

    public bool IsTextSeparatorSilentOcrScopeEnabled
    {
        get => IsTextSeparatorScopeEnabled(TextSeparatorHandleScope.SilentOcr);
        set => SetTextSeparatorScope(TextSeparatorHandleScope.SilentOcr, value);
    }

    /// <summary>
    /// 「也视为选字的程序」的逗号分隔文本，写回时整体替换 <see cref="Settings.MouseSelectionTextProcesses"/>。
    /// </summary>
    public string MouseSelectionTextProcessesText
    {
        get => MouseSelectionProcessList.Format(Settings.MouseSelectionTextProcesses);
        set
        {
            var processes = MouseSelectionProcessList.Parse(value);
            if (Settings.MouseSelectionTextProcesses?.SequenceEqual(processes) == true)
            {
                // 内容未变时仍刷新一次，让输入框显示规范化后的文本。
                OnPropertyChanged();
                return;
            }

            Settings.MouseSelectionTextProcesses = processes;
        }
    }

    private bool IsTextSeparatorScopeEnabled(TextSeparatorHandleScope scope)
        => (Settings.TextSeparatorHandleScopes & scope) == scope;

    private void SetTextSeparatorScope(TextSeparatorHandleScope scope, bool isEnabled)
    {
        var current = Settings.TextSeparatorHandleScopes;
        var updated = isEnabled ? current | scope : current & ~scope;
        if (updated == current)
            return;

        Settings.TextSeparatorHandleScopes = updated;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Settings.TextPreprocessing)) OnPropertyChanged(nameof(TextPreprocessingStatus));
        if (e.PropertyName == nameof(Settings.TextSeparatorHandleScopes))
        {
            OnTextSeparatorScopePropertiesChanged();
        }
        else if (e.PropertyName == nameof(Settings.MouseSelectionTextProcesses))
        {
            OnPropertyChanged(nameof(MouseSelectionTextProcessesText));
        }
    }

    private void OnTextSeparatorScopePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsTextSeparatorMouseSelectionScopeEnabled));
        OnPropertyChanged(nameof(IsTextSeparatorCrosswordScopeEnabled));
        OnPropertyChanged(nameof(IsTextSeparatorIncrementalScopeEnabled));
        OnPropertyChanged(nameof(IsTextSeparatorClipboardMonitorScopeEnabled));
        OnPropertyChanged(nameof(IsTextSeparatorScreenshotTranslateScopeEnabled));
        OnPropertyChanged(nameof(IsTextSeparatorSilentOcrScopeEnabled));
    }

    private void InitializeMainHeaderActions()
    {
        Settings.EnsureMainHeaderVisibleActionsInitialized();

        var normalizedVisible = MainHeaderActions.Normalize(Settings.MainHeaderVisibleActions);

        _isSyncingMainHeaderActions = true;
        try
        {
            ReplaceItems(VisibleHeaderActions, normalizedVisible);

            var visibleSet = normalizedVisible.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var availableActions = MainHeaderActions.DefaultOrder
                .Where(action => !visibleSet.Contains(action))
                .ToList();

            ReplaceItems(AvailableHeaderActions, availableActions);
        }
        finally
        {
            _isSyncingMainHeaderActions = false;
        }

        Settings.ApplyMainHeaderVisibleActions(normalizedVisible);
    }

    private void OnMainHeaderActionsChanged(object? _, NotifyCollectionChangedEventArgs __)
    {
        if (_isSyncingMainHeaderActions || _isMainHeaderSyncPending)
        {
            return;
        }

        _isMainHeaderSyncPending = true;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            _isMainHeaderSyncPending = false;
            SyncMainHeaderActions();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _isMainHeaderSyncPending = false;
            SyncMainHeaderActions();
        }));
    }

    private void SyncMainHeaderActions()
    {
        if (_isSyncingMainHeaderActions)
        {
            return;
        }

        _isSyncingMainHeaderActions = true;
        try
        {
            var normalizedVisible = MainHeaderActions.Normalize(VisibleHeaderActions);
            ReplaceItemsIfDifferent(VisibleHeaderActions, normalizedVisible);

            var visibleSet = normalizedVisible.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var availableActions = MainHeaderActions.DefaultOrder
                .Where(action => !visibleSet.Contains(action))
                .ToList();
            ReplaceItemsIfDifferent(AvailableHeaderActions, availableActions);

            Settings.ApplyMainHeaderVisibleActions(normalizedVisible);
        }
        finally
        {
            _isSyncingMainHeaderActions = false;
        }
    }

    private static void ReplaceItems(ObservableCollection<string> target, IEnumerable<string> source)
    {
        target.Clear();
        foreach (var item in source)
        {
            target.Add(item);
        }
    }

    private static void ReplaceItemsIfDifferent(ObservableCollection<string> target, IReadOnlyList<string> source)
    {
        if (target.Count == source.Count && target.SequenceEqual(source))
        {
            return;
        }

        ReplaceItems(target, source);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
            _i18n.OnLanguageChanged -= _preprocessingLanguageChanged;
        }

        base.Dispose(disposing);
    }
}
