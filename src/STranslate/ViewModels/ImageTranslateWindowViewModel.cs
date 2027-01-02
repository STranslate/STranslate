using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iNKORE.UI.WPF.Modern;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using STranslate.Controls;
using STranslate.Core;
using STranslate.Helpers;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.Views.Pages;
using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Bitmap = System.Drawing.Bitmap;

namespace STranslate.ViewModels;

public partial class ImageTranslateWindowViewModel : ObservableObject, IDisposable
{
    #region Constructor & DI

    public ImageTranslateWindowViewModel(
        ILogger<ImageTranslateWindowViewModel> logger,
        Settings settings,
        HotkeySettings hotkeySettings,
        DataProvider dataProvider,
        MainWindowViewModel mainWindowViewModel,
        OcrService ocrService,
        TranslateService translateService,
        TextPreprocessingService textPreprocessingService,
        TtsService ttsService,
        Internationalization i18n,
        ISnackbar snackbar,
        INotification notification)
    {
        _logger = logger;
        Settings = settings;
        HotkeySettings = hotkeySettings;
        DataProvider = dataProvider;
        _mainWindowViewModel = mainWindowViewModel;
        _ocrService = ocrService;
        _translateService = translateService;
        _textPreprocessingService = textPreprocessingService;
        _ttsService = ttsService;
        _i18n = i18n;
        _snackbar = snackbar;
        _notification = notification;

        OcrEngines = [];
        RefreshOcrEngines();
        _transCollectionView = new() { Source = _translateService.Services };
        _transCollectionView.Filter += OnTransFilter;
        SelectedTranslateEngine = _translateService.ImageTranslateService;

        _ocrService.Services.CollectionChanged += OnOcrServicesCollectionChanged;
        foreach (var service in _ocrService.Services)
        {
            service.PropertyChanged += OnOcrEnginePropertyChanged;
        }
        _ocrService.PropertyChanged += OnOcrServicePropertyChanged;

        // 监听图片翻译服务切换
        _translateService.PropertyChanged += OnTranServicePropertyChanged;

        Settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    private readonly ILogger<ImageTranslateWindowViewModel> _logger;

    #endregion

    #region Properties

    public Settings Settings { get; }
    public HotkeySettings HotkeySettings { get; }
    public DataProvider DataProvider { get; }

    private readonly MainWindowViewModel _mainWindowViewModel;
    private readonly OcrService _ocrService;
    private readonly TranslateService _translateService;
    private readonly TextPreprocessingService _textPreprocessingService;
    private readonly TtsService _ttsService;
    private readonly Internationalization _i18n;
    private readonly ISnackbar _snackbar;
    private readonly INotification _notification;
    private bool _disposed;
    internal bool IsSaveDialogOpen { get; private set; }
    // 显示/隐藏右侧文本面板时窗口宽度的换算：显示时翻倍再减去边距，隐藏时反向还原。
    private const double WidthMultiplier = 2;
    private const double WidthAdjustment = 12;

    [ObservableProperty]
    public partial BitmapSource? DisplayImage { get; set; }

    [ObservableProperty]
    public partial ImageTranslateOverlayDocument? DisplayOverlayDocument { get; set; }

    [ObservableProperty]
    public partial bool IsShowingFitToWindow { get; set; } = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPin))]
    public partial bool IsExecuting { get; set; } = false;

    public bool CanPin => !IsExecuting && !_disposed &&
        _sourceImage != null && _resultOverlayDocument is { IsEmpty: false };
    internal BitmapSource? SourceImage => _sourceImage;
    internal ImageTranslateOverlayDocument? ResultOverlay => _resultOverlayDocument;
    internal IReadOnlyList<OcrWord> OriginalSelectionWords => _originalSelectionWords;
    internal IReadOnlyList<OcrWord> TranslatedSelectionWords => _translatedSelectionWords;

    internal void ReportPinFailure(Exception exception)
    {
        _logger.LogError(exception, "Failed to pin image translation");
        _snackbar.ShowError($"{_i18n.GetTranslation("ImageTranslatePinFailed")}: {exception.Message}");
    }

    [ObservableProperty]
    public partial string ProcessRingText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsNoLocationInfoVisible { get; set; } = false;

    /// <summary>
    /// 翻译结果
    /// </summary>
    [ObservableProperty]
    public partial string Result { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ObservableCollection<OcrWord> OcrWords { get; set; } = [];

    /// <summary>
    /// 原始图像
    /// </summary>
    private BitmapSource? _sourceImage;

    private int _executionId;
    private Service? _imageOcrService;
    private ImageTranslateOcrSnapshot? _ocrSnapshot;
    private LayoutAnalysisMode? _layoutMode;
    private IReadOnlyList<OcrLayoutBlock> _layoutBlocks = [];
    private OcrAnnotation? _annotation;

    /// <summary>
    /// 译文矢量覆盖文档。
    /// </summary>
    private ImageTranslateOverlayDocument? _resultOverlayDocument;

    private ObservableCollection<OcrWord> _originalSelectionWords = [];
    private ObservableCollection<OcrWord> _translatedSelectionWords = [];

    [ObservableProperty]
    public partial ObservableCollection<Service> OcrEngines { get; set; }

    [ObservableProperty]
    public partial Service? SelectedOcrEngine { get; set; } = null;

    // 翻译服务过滤掉词典服务
    private readonly CollectionViewSource _transCollectionView;
    public ICollectionView TransCollectionView => _transCollectionView.View;

    [ObservableProperty]
    public partial Service? SelectedTranslateEngine { get; set; } = null;

    #endregion

    #region Commands

    // 新截图、导入和粘贴传位图。自动重排复用当前图，显式重试先使识别快照失效。
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ExecuteAsync(Bitmap? bitmap, CancellationToken cancellationToken)
    {
        if (_disposed || (bitmap == null && _sourceImage == null)) return;

        using var activity = App.BeginActivity();
        // 新图会通过 AsyncRelayCommand 取消上一轮。旧插件可能在新图显示后才返回。
        var executionId = ++_executionId;
        IsExecuting = true;
        try
        {
            if (bitmap != null)
            {
                Clear();
                ShowSourceImage(bitmap);
            }

            var ocrPlugin = RefreshOcrEngines();
            cancellationToken.ThrowIfCancellationRequested();
            if (ocrPlugin == null || SelectedOcrEngine == null)
            {
                ClearRecognition();
                Helper.PromptConfigureService(
                    _i18n.GetTranslation("ImageTranslateOcrServiceNotFoundTitle"),
                    _i18n.GetTranslation("ImageTranslateOcrServiceNotFoundMessage"),
                    nameof(OcrPage));
                return;
            }

            // 专用服务被删除或默认引擎失效后，自动重排不能把旧图交给另一个兜底服务。
            if (bitmap == null && _ocrService.ImageTranslateOcrService == null &&
                !Equals(_imageOcrService, SelectedOcrEngine))
            {
                ClearRecognition();
                _snackbar.ShowWarning(_i18n.GetTranslation("ImageTranslateOcrServiceNotFoundMessage"));
                return;
            }

            _imageOcrService = SelectedOcrEngine;
            var recognition = new ImageTranslateOcrOptions(SelectedOcrEngine, ocrPlugin,
                Settings.ImageTranslateOcrLanguage, Settings.ImageQuality,
                (ocrPlugin as ISharedPromptPlugin)?.PromptSelection.SelectedPrompt);
            var translation = CaptureTranslationOptions();
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = _ocrSnapshot;
            if (snapshot == null || !snapshot.Matches(recognition))
            {
                if (bitmap == null)
                    ClearRecognition();
                ProcessRingText = _i18n.GetTranslation("RecognizingImageText");
                var result = await ocrPlugin.RecognizeAsync(CreateOcrRequest(bitmap, recognition), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!result.IsSuccess || string.IsNullOrEmpty(result.Text))
                {
                    _snackbar.ShowError(_i18n.GetTranslation("OcrFailed"));
                    return;
                }

                snapshot = new ImageTranslateOcrSnapshot(recognition, result);
                Utilities.PrepareOcrResult(snapshot.Result);
                _ocrSnapshot = snapshot;
                if (Settings.CopyAfterOcr)
                    ClipboardHelper.SetText(snapshot.Result.Text);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // 分段模式变化时从识别快照重排。只切换翻译语言或服务时复用原文分块。
            if (_layoutMode != Settings.LayoutAnalysisMode)
                ApplyLayoutAnalysis(snapshot.Result);
            ClearTranslation();

            if (translation == null)
            {
                _snackbar.ShowWarning(_i18n.GetTranslation("NoTranslateService"));
                return;
            }

            ProcessRingText = _i18n.GetTranslation("TranslatingText");
            var translations = await TranslateBlocksAsync(_layoutBlocks, translation, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ApplyTranslationResult(translations);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // 关闭或换图后丢弃迟到的插件异常。
        }
        catch (Exception ex)
        {
            _snackbar.ShowError($"{_i18n.GetTranslation("ImtransFailed")}\n{ex.Message}");
            _logger.LogError(ex, "Image Translate execution failed");
            ClearRecognition();
        }
        finally
        {
            if (executionId == _executionId)
            {
                if (cancellationToken.IsCancellationRequested)
                    ClearRecognition();
                IsExecuting = false;
            }
        }
    }

    [RelayCommand]
    private Task ImTransOcrAsync(Window? window)
        => _mainWindowViewModel.ImageTranslateInternalAsync(hideExistingWindows: window is not null);

    [RelayCommand]
    private Task ReExecuteAsync()
    {
        if (_disposed || _sourceImage == null || IsExecuting) return Task.CompletedTask;
        // 用户明确要求用当前选中的服务重新识别。
        _imageOcrService = SelectedOcrEngine;
        _ocrSnapshot = null;
        return ExecuteCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        var window = await _mainWindowViewModel.OpenSettingsInternalAsync(null);

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            window.Navigate(nameof(OcrPage), selectedService: SelectedOcrEngine);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            window.Navigate(nameof(TranslatePage), selectedService: SelectedTranslateEngine);
        }
        else
            window.Navigate(nameof(StandalonePage));
    }

    [RelayCommand]
    private void SwitchImage() => Settings.IsImTranShowingAnnotated = !Settings.IsImTranShowingAnnotated;

    [RelayCommand]
    private void ToggleTextControl() => Settings.IsImTranShowingTextControl = !Settings.IsImTranShowingTextControl;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task PlayAudioAsync(string text, CancellationToken cancellationToken)
    {
        using var activity = App.BeginActivity();
        var ttsSvc = _ttsService.GetActiveSvc<ITtsPlugin>();
        if (ttsSvc == null)
        {
            Helper.PromptConfigureService(
                _i18n.GetTranslation("Prompt"),
                _i18n.GetTranslation("TtsServiceNotFound"),
                nameof(TtsPage));
            return;
        }

        await TtsService.TryPlayAsync(ttsSvc, text, cancellationToken);
    }

    [RelayCommand]
    private void Copy(string text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
            _snackbar.ShowSuccess(_i18n.GetTranslation("CopySuccess"));
        }
        else
        {
            _snackbar.ShowWarning(_i18n.GetTranslation("NoCopyContent"));
        }
    }

    [RelayCommand]
    private void RemoveLineBreaks(TextBox textBox) =>
        Utilities.TransformText(textBox, t => t.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " "));

    [RelayCommand]
    private void RemoveSpaces(TextBox textBox) =>
        Utilities.TransformText(textBox, t => t.Replace(" ", string.Empty));

    [RelayCommand]
    private void CopyImage(ImageZoom? imageZoom)
    {
        var text = imageZoom?.SelectedText;
        try
        {
            if (!string.IsNullOrEmpty(text))
            {
                Clipboard.SetText(text);
                _snackbar.ShowSuccess(_i18n.GetTranslation("CopySuccess"));
                return;
            }

            if (_sourceImage != null)
            {
                Clipboard.SetImage(_sourceImage);
                _snackbar.ShowSuccess(_i18n.GetTranslation("CopySuccess"));
                return;
            }

            _snackbar.ShowWarning(_i18n.GetTranslation("NoCopyContent"));
        }
        catch (Exception ex)
        {
            _snackbar.ShowError($"{_i18n.GetTranslation("CopyFailed")}: {ex.Message}");
        }
    }

    [RelayCommand]
    private void SelectAllText(ImageZoom? imageZoom) => imageZoom?.SelectAllText();

    [RelayCommand]
    private void SaveImage()
    {
        var displayImage = DisplayImage;
        var overlayDocument = DisplayOverlayDocument;
        if (displayImage is null)
        {
            _snackbar.ShowWarning(_i18n.GetTranslation("NoImageToSave"));
            return;
        }

        var saveFileDialog = new SaveFileDialog
        {
            Title = _i18n.GetTranslation("SaveAs"),
            Filter = "PNG Files (*.png)|*.png|JPEG Files (*.jpg;*.jpeg)|*.jpg;*.jpeg|All Files (*.*)|*.*",
            FileName = $"{DateTime.Now:yyyyMMddHHmmssfff}",
            DefaultDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            AddToRecent = true
        };

        IsSaveDialogOpen = true;
        try
        {
            if (saveFileDialog.ShowDialog() != true)
                return;
        }
        finally
        {
            IsSaveDialogOpen = false;
        }

        try
        {
            BitmapEncoder encoder = saveFileDialog.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                        ? new PngBitmapEncoder()
                        : new JpegBitmapEncoder();
            var imageToSave = ImageTranslateRenderer.RenderDisplayImage(displayImage, overlayDocument);
            encoder.Frames.Add(BitmapFrame.Create(imageToSave));

            using var fs = new FileStream(saveFileDialog.FileName, FileMode.Create);
            encoder.Save(fs);

            _snackbar.ShowSuccess(_i18n.GetTranslation("SaveSuccess"));
        }
        catch (Exception ex)
        {
            _snackbar.ShowError($"{_i18n.GetTranslation("SaveFailed")}: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task OpenClipboardImageAsync()
    {
        var bitmapSource = Clipboard.GetImage();
        if (bitmapSource == null)
        {
            _snackbar.ShowWarning(_i18n.GetTranslation("NoImageInClipboard"));
            return;
        }

        using var bitmap = Utilities.ToBitmap(bitmapSource, Settings.GetBitmapEncoder());
        await ExecuteCommand.ExecuteAsync(bitmap);
    }

    [RelayCommand]
    private async Task OpenImageFileAsync()
    {
        var openFileDialog = new OpenFileDialog
        {
            Title = _i18n.GetTranslation("ImportFromFile"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp",
            RestoreDirectory = true
        };

        if (openFileDialog.ShowDialog() != true) return;

        await using var fs = new FileStream(openFileDialog.FileName, FileMode.Open, FileAccess.Read);
        var bytes = new byte[fs.Length];
        _ = await fs.ReadAsync(bytes);

        using var bitmap = Utilities.ToBitmap(bytes);
        await ExecuteCommand.ExecuteAsync(bitmap);
    }

    [RelayCommand]
    private void ZoomOut(ImageZoom? element) => element?.ZoomOut();

    [RelayCommand]
    private void ZoomIn(ImageZoom? element) => element?.ZoomIn();

    [RelayCommand]
    private void FitToWindowSize(ImageZoom? element)
    {
        IsShowingFitToWindow = false;
        element?.Reset();
    }

    [RelayCommand]
    private void FitToActualSize(ImageZoom? element)
    {
        IsShowingFitToWindow = true;
        element?.ResetActualSize();
    }

    [RelayCommand]
    private void Cancel(Window window)
    {
        CancelOperations();
        window.Close();
    }

    #endregion

    #region Event Handlers

    private void OnTransFilter(object sender, FilterEventArgs e) => e.Accepted = e.Item is Service service && service.Supports<ITranslatePlugin>();

    // 添加标志位防止循环更新
    private bool _isUpdatingTranslateEngine = false;

    private void OnTranServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TranslateService.ImageTranslateService) ||
            _isUpdatingTranslateEngine)
            return;

        _isUpdatingTranslateEngine = true;
        try
        {
            SelectedTranslateEngine = _translateService.ImageTranslateService;
        }
        finally
        {
            _isUpdatingTranslateEngine = false;
        }
    }

    partial void OnSelectedTranslateEngineChanged(Service? value)
    {
        if (_isUpdatingTranslateEngine) return;

        _isUpdatingTranslateEngine = true;
        try
        {
            // 如果当前选中项被删除以后会自动触发选中临近的一项，关闭该VM绑定界面则没有该影响
            if (value == null)
                _translateService.DeactiveImTran();
            else
                _translateService.ActiveImTran(value);
        }
        finally
        {
            _isUpdatingTranslateEngine = false;
        }

        if (value != null)
            ReExecuteIfEnabled(Settings.ImageTranslateOnTranslateServiceChanged);
    }

    private bool _isUpdatingOcrEngine = false;

    internal IOcrPlugin? RefreshOcrEngines(bool queryCapabilities = false)
    {
        _isUpdatingOcrEngine = true;
        try
        {
            // 打开窗口只解析当前引擎。展开列表时才查询其他 OCR 服务的坐标能力。
            var (selected, candidates) = _ocrService.GetImageTranslateOcrServices(queryCapabilities);
            if (!OcrEngines.SequenceEqual(candidates, ReferenceEqualityComparer.Instance))
                OcrEngines = new(candidates);
            // Service.Equals 仅比较 ID。替换同 ID 对象时先解除旧引用，避免属性通知被跳过。
            if (!ReferenceEquals(SelectedOcrEngine, selected) && Equals(SelectedOcrEngine, selected))
                SelectedOcrEngine = null;
            SelectedOcrEngine = selected;
            return selected?.InitializedPlugin as IOcrPlugin;
        }
        finally
        {
            _isUpdatingOcrEngine = false;
        }
    }

    private void OnOcrServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OcrService.ImageTranslateOcrService))
        {
            RefreshOcrEngines();
        }
    }

    private void OnOcrServicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (Service service in e.NewItems)
            {
                service.PropertyChanged += OnOcrEnginePropertyChanged;
            }
        }
        if (e.OldItems != null)
        {
            foreach (Service service in e.OldItems)
            {
                service.PropertyChanged -= OnOcrEnginePropertyChanged;
            }
        }

        RefreshOcrEngines();
    }

    private void OnOcrEnginePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Service.IsEnabled))
        {
            RefreshOcrEngines();
        }
    }

    /// <summary>
    /// 图片翻译窗口中的 OCR 选择映射到独立的图片翻译 OCR 服务
    /// </summary>
    partial void OnSelectedOcrEngineChanged(Service? oldValue, Service? newValue)
    {
        if (_isUpdatingOcrEngine)
            return;

        if (newValue == null)
        {
            _ocrService.DeactiveImTranOcr();
        }
        else
        {
            if (OcrService.SupportsBoxPoints(newValue))
            {
                _ocrService.ActiveImTranOcr(newValue);
                ReExecuteIfEnabled(Settings.ImageTranslateOnOcrServiceChanged);
            }
        }
    }

    // 属性回调共用重新执行入口，避免初始化、关闭后或执行中重复请求。
    private async void ReExecuteIfEnabled(bool enabled)
    {
        if (!enabled || _disposed || _sourceImage == null || IsExecuting)
            return;

        try
        {
            await ExecuteCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "图片翻译选项切换后重新执行失败");
            _snackbar.ShowError($"{_i18n.GetTranslation("ImtransFailed")}\n{ex.Message}");
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Settings.ImageTranslateOcrLanguage):
            case nameof(Settings.ImageTranslateSourceLang):
            case nameof(Settings.ImageTranslateTargetLang):
                ReExecuteIfEnabled(Settings.ImageTranslateOnLanguageChanged);
                break;
            case nameof(Settings.LayoutAnalysisMode):
                ReExecuteIfEnabled(Settings.ImageTranslateOnLayoutChanged);
                break;
            case nameof(Settings.IsImTranShowingTextControl):
                Settings.ImTranWindowWidth = Settings.IsImTranShowingTextControl
                        ? Settings.ImTranWindowWidth * WidthMultiplier - WidthAdjustment
                        : (Settings.ImTranWindowWidth + WidthAdjustment) / WidthMultiplier;
                break;
            case nameof(Settings.IsImTranShowingAnnotated):
                RefreshDisplayState();
                break;
        }
    }

    #endregion

    #region Private Methods

    private void Clear()
    {
        _sourceImage = null;
        _imageOcrService = null;
        IsShowingFitToWindow = false;
        ClearRecognition();
    }

    private void ClearRecognition()
    {
        _ocrSnapshot = null;
        _layoutBlocks = [];
        _layoutMode = null;
        _annotation = null;
        IsNoLocationInfoVisible = false;
        _originalSelectionWords = [];
        ClearTranslation();
    }

    private void ClearTranslation()
    {
        Result = string.Empty;
        _resultOverlayDocument = null;
        _translatedSelectionWords = [];
        RefreshDisplayState();
        OnPropertyChanged(nameof(CanPin));
    }

    private void ShowSourceImage(Bitmap bitmap)
    {
        _sourceImage = Utilities.ToDisplayBitmapSource(bitmap, Settings.GetImageFormat());
        DisplayImage = _sourceImage;
    }

    private OcrRequest CreateOcrRequest(Bitmap? bitmap, ImageTranslateOcrOptions options)
    {
        // 显式重试或识别参数失效时从窗口原图恢复临时位图，在插件调用前即可释放。
        using var retry = bitmap == null ? Utilities.ToBitmapForRetry(_sourceImage!, Settings.GetBitmapEncoder()) : null;
        if (retry != null)
            ShowSourceImage(retry);
        var image = bitmap ?? retry!;
        return new OcrRequest(Utilities.ToBytes(image, Settings.GetImageFormat()), options.Language, image.Width, image.Height)
        {
            Prompt = options.Prompt
        };
    }

    private sealed record ImageTranslationOptions(ITranslatePlugin Plugin, SharedPrompt? Prompt,
        TextPreprocessingSettings? Preprocessing, LangEnum Source, LangEnum Target, LangDetectOptions Detection);

    private ImageTranslationOptions? CaptureTranslationOptions()
    {
        var plugin = _translateService.GetImageTranslatePlugin();
        if (plugin == null) return null;

        return new ImageTranslationOptions(plugin, (plugin as ISharedPromptPlugin)?.PromptSelection.SelectedPrompt,
            Settings.TextPreprocessing?.Clone(), Settings.ImageTranslateSourceLang, Settings.ImageTranslateTargetLang,
            new LangDetectOptions(Settings.ImageTranslateLanguageDetector, Settings.ImageTranslateLocalDetectorRate,
                Settings.ImageTranslateSourceLangIfAuto, Settings.ImageTranslateFirstLanguage, Settings.ImageTranslateSecondLanguage));
    }

    private async Task<IReadOnlyDictionary<OcrLayoutBlock, string>> TranslateBlocksAsync(
        IReadOnlyList<OcrLayoutBlock> blocks, ImageTranslationOptions options, CancellationToken cancellationToken)
    {
        var translations = new ConcurrentDictionary<OcrLayoutBlock, string>();
        var preprocessingErrors = new ConcurrentDictionary<(string RuleId, string ErrorKind), TextPreprocessingException>();
        await Parallel.ForEachAsync(blocks, cancellationToken, async (block, token) =>
        {
            try
            {
                var result = await DirectTranslationRunner.TranslateAsync(block.Text, options.Preprocessing,
                    _textPreprocessingService, options.Plugin,
                    (text, detectToken) => LanguageDetector.GetLanguageAsync(text,
                        options.Source, options.Target, detectToken,
                        onCompleted: (isSuccess, _) =>
                        {
                            if (!isSuccess && !detectToken.IsCancellationRequested)
                                _snackbar.ShowWarning(_i18n.GetTranslation("LanguageDetectionFailed"));
                        },
                        options: options.Detection), token, options.Prompt).ConfigureAwait(false);
                if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.Text))
                    translations[block] = ImageTranslateTextOverlayLayout.NormalizeOverlayText(result.Text);
            }
            catch (TextPreprocessingException ex)
            {
                _logger.LogWarning("图片翻译预处理失败，规则 {RuleId}，错误类型 {ErrorKind}", ex.RuleId, ex.ErrorKind);
                preprocessingErrors.TryAdd((ex.RuleId, ex.ErrorKind), ex);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning("图片翻译单块请求失败，异常类型 {ErrorType}", ex.GetType().Name);
            }
        });

        cancellationToken.ThrowIfCancellationRequested();
        var failedBlocks = blocks.Count - translations.Count;
        if (failedBlocks > 0)
            _snackbar.ShowWarning(TextPreprocessingErrorText.FormatImageFailures(
                failedBlocks, preprocessingErrors.Values, _i18n.GetTranslation));
        return translations;
    }

    private void ApplyTranslationResult(IReadOnlyDictionary<OcrLayoutBlock, string> translations)
    {
        // 仅在显示副本上使用译文。失败块保留原文，下一轮翻译仍从原始布局块读取。
        var displayBlocks = new List<OcrLayoutBlock>(_layoutBlocks.Count);
        var translatedBlocks = new HashSet<OcrLayoutBlock>();
        foreach (var block in _layoutBlocks)
        {
            if (translations.TryGetValue(block, out var text))
            {
                var translated = block.WithText(text);
                translatedBlocks.Add(translated);
                displayBlocks.Add(translated);
            }
            else
                displayBlocks.Add(block);
        }

        var overlay = ImageTranslateRenderer.CreateTranslationResult(
            displayBlocks, translatedBlocks, GetOverlayTheme());
        _resultOverlayDocument = overlay;
        _translatedSelectionWords = new ObservableCollection<OcrWord>(overlay.SelectableWords);
        // 失败块按原始行保留换行，与图上全选、贴图复制一致。
        Result = string.Concat(_translatedSelectionWords.Select(word => word.Text));
        RefreshDisplayState();
        OnPropertyChanged(nameof(CanPin));
    }

    private void RefreshSelectableOcrWords()
    {
        OcrWords = Settings.IsImTranShowingAnnotated || _resultOverlayDocument == null
            ? _originalSelectionWords
            : _translatedSelectionWords;
    }

    private void RefreshDisplayState()
    {
        if (Settings.IsImTranShowingAnnotated)
        {
            DisplayImage = _annotation?.GetImage() ?? _sourceImage;
            DisplayOverlayDocument = null;
        }
        else
        {
            DisplayImage = _sourceImage;
            DisplayOverlayDocument = _resultOverlayDocument;
        }

        RefreshSelectableOcrWords();
    }

    private ImageTranslateOverlayTheme GetOverlayTheme() =>
        Settings.ColorScheme == ElementTheme.Dark
            ? ImageTranslateOverlayTheme.Dark
            : ImageTranslateOverlayTheme.Light;

    #endregion


    #region Text Segmentation

    /// <summary>
    /// 按当前分段模式生成布局块。
    /// </summary>
    /// <param name="ocrResult">OCR 识别结果</param>
    private void ApplyLayoutAnalysis(OcrResult ocrResult)
    {
#if DEBUG
        var originalCount = ocrResult.OcrContents.Count;
        System.Diagnostics.Debug.WriteLine($"原始文本块数量: {originalCount}");
#endif

        var layoutBlocks = OcrLayoutAnalyzer.AnalyzeBlocks(ocrResult, Settings.LayoutAnalysisMode);
        _layoutBlocks = layoutBlocks;
        _layoutMode = Settings.LayoutAnalysisMode;
        IsNoLocationInfoVisible = layoutBlocks.All(block => block.BoxPoints.Count == 0);
        _annotation = OcrAnnotation.Create(_sourceImage!, layoutBlocks.Select(block => block.BoxPoints));
        _originalSelectionWords = OcrWordBuilder.CreateFromLayoutBlocks(layoutBlocks);

#if DEBUG
        var finalCount = layoutBlocks.Count;
        System.Diagnostics.Debug.WriteLine($"合并后文本块数量: {finalCount}");
        if (originalCount > 0)
            System.Diagnostics.Debug.WriteLine($"合并率: {(originalCount - finalCount) / (double)originalCount * 100:F1}%");

        // 输出每个合并后的文本块
        for (int i = 0; i < layoutBlocks.Count; i++)
        {
            var block = layoutBlocks[i];
            System.Diagnostics.Debug.WriteLine(
                $"文本块 {i + 1}: [{block.Source}] confidence={block.Confidence:F2}, lines={block.LineBoxPoints.Count}");
        }
#endif
    }

    #endregion

    #region Cancel & IDisposable

    public void CancelOperations()
    {
        _executionId++;
        ExecuteCancelCommand.Execute(null);
        PlayAudioCancelCommand.Execute(null);
        Clear();
        IsExecuting = false;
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

        if (disposing)
        {
            // 取消订阅事件，防止内存泄漏
            _ocrService.Services.CollectionChanged -= OnOcrServicesCollectionChanged;
            _ocrService.PropertyChanged -= OnOcrServicePropertyChanged;
            foreach (var service in _ocrService.Services)
            {
                service.PropertyChanged -= OnOcrEnginePropertyChanged;
            }
            _transCollectionView.Filter -= OnTransFilter;
            _translateService.PropertyChanged -= OnTranServicePropertyChanged;
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
            // 直接释放作用域时可能没有经过窗口的 OnClosing。
            CancelOperations();
        }

        _disposed = true;
    }

    #endregion
}
