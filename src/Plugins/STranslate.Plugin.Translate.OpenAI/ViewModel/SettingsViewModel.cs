using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Extensions.Logging;
using STranslate.Plugin.Translate.OpenAI.View;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Windows;

namespace STranslate.Plugin.Translate.OpenAI.ViewModel;

public partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IPluginContext _context;
    private readonly Settings _settings;
    private bool _isUpdating = false;
    private bool _disposed;
    public Main Main { get; }

    public SettingsViewModel(IPluginContext context, Settings settings, Main main)
    {
        _context = context;
        _settings = settings;
        Main = main;

        ApiMode = _settings.ApiMode;
        Url = _settings.Url;
        ApiKey = _settings.ApiKey;
        Model = _settings.Model;
        _settings.Models ??= [];
        UpdateModelChoices([]);
        Temperature = _settings.Temperature;
        SendTemperature = _settings.SendTemperature;
        AdditionalParametersJson = _settings.AdditionalParametersJson ?? string.Empty;

        PropertyChanged += OnPropertyChanged;
    }

    private void UpdateModelChoices(IReadOnlyList<string> discovered)
    {
        var ordered = discovered.Concat(_settings.Models).Append(Model ?? string.Empty)
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var choices = ordered.ToHashSet(StringComparer.Ordinal);

        // 服务返回的模型优先展示。原地更新列表，以保留 ComboBox 的选择和编辑文本。
        for (var index = Models.Count - 1; index >= 0; index--)
            if (!choices.Contains(Models[index]))
                Models.RemoveAt(index);
        for (var index = 0; index < ordered.Length; index++)
        {
            var id = ordered[index];
            if (index < Models.Count && Models[index] == id) continue;
            var previous = Models.IndexOf(id);
            if (previous < 0) Models.Insert(index, id);
            else Models.Move(previous, index);
        }
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ApiMode):
                _settings.ApiMode = ApiMode;
                break;
            case nameof(ApiKey):
                _settings.ApiKey = ApiKey;
                ResetModelList();
                break;
            case nameof(Url):
                _settings.Url = Url;
                ResetModelList();
                break;
            case nameof(Model):
                _settings.Model = Model ?? string.Empty;
                break;
            case nameof(SendTemperature):
                _settings.SendTemperature = SendTemperature;
                break;
            case nameof(Temperature):
                // 舍入到一位小数，避免浮点精度问题
                _settings.Temperature = Math.Round(Temperature, 1);
                break;
            case nameof(AdditionalParametersJson):
                _settings.AdditionalParametersJson = AdditionalParametersJson;
                break;
            default:
                return;
        }
        _context.SaveSettingStorage<Settings>();
    }

    [ObservableProperty] public partial string ValidateResult { get; set; } = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AdditionalParametersSummary))]
    public partial OpenAIApiMode ApiMode { get; set; }
    [ObservableProperty] public partial string Url { get; set; }
    [ObservableProperty] public partial string ApiKey { get; set; }
    [ObservableProperty] public partial string? Model { get; set; }
    public ObservableCollection<string> Models { get; } = [];
    [ObservableProperty] public partial string ModelListStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial double Temperature { get; set; }
    [ObservableProperty] public partial bool SendTemperature { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AdditionalParametersSummary))]
    public partial string AdditionalParametersJson { get; private set; }

    public string AdditionalParametersSummary
    {
        get
        {
            const string prefix = "STranslate_Plugin_Translate_OpenAI_AdditionalParameters_";
            try
            {
                var parameters = OpenAIProtocol.ParseAdditionalParameters(ApiMode, AdditionalParametersJson, _context.GetTranslation);
                if (parameters.Count == 0) return _context.GetTranslation(prefix + "Empty");

                var names = parameters.Select(parameter => parameter.Key.ReplaceLineEndings(" ")).Take(2).ToArray();
                var preview = names.Length == 1 ? names[0] : string.Format(_context.GetTranslation(prefix + "KeyPair"), names[0], names[1]);
                if (parameters.Count > names.Length) preview += "…";
                return string.Format(_context.GetTranslation(prefix + "Summary"), parameters.Count, preview);
            }
            catch (FormatException)
            {
                return _context.GetTranslation(prefix + "NeedsReview");
            }
        }
    }

    public string FinalUrl => OpenAIProtocol.BuildFinalUrl(Url, ApiMode);

    partial void OnApiModeChanged(OpenAIApiMode value) => OnPropertyChanged(nameof(FinalUrl));

    partial void OnUrlChanged(string value) => OnPropertyChanged(nameof(FinalUrl));

    private void ResetModelList()
    {
        RefreshModelsCommand.Cancel();
        ModelListStatus = string.Empty;
        UpdateModelChoices([]);
    }

    // 取消后允许立即重试，即使上一条 HTTP 请求仍在结束。
    [RelayCommand(IncludeCancelCommand = true, AllowConcurrentExecutions = true)]
    private async Task RefreshModelsAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;
        try
        {
            var ids = await OpenAIProtocol.GetModelsAsync(_context.HttpService, Url, ApiMode, ApiKey, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            UpdateModelChoices(ids);
            ModelListStatus = ids.Count == 0
                ? _context.GetTranslation("STranslate_Plugin_Translate_OpenAI_ModelsUnavailable")
                : string.Format(_context.GetTranslation("STranslate_Plugin_Translate_OpenAI_ModelsLoaded"), ids.Count);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ModelListStatus = _context.GetTranslation("STranslate_Plugin_Translate_OpenAI_ModelsUnavailable");
            if (ex is HttpRequestException { StatusCode: { } status })
                ModelListStatus += $" (HTTP {(int)status})";
        }
    }

    public void CommitModel(string text)
    {
        if (_isUpdating || _disposed) return;

        using var _ = new UpdateGuard(this);
        var id = text.Trim();
        var added = id.Length > 0 && !_settings.Models.Contains(id);
        if (added) _settings.Models.Add(id);
        if (id.Length > 0 && !Models.Contains(id)) Models.Add(id);
        if (Model != id)
            Model = id;
        else if (added)
            _context.SaveSettingStorage<Settings>();
    }

    [RelayCommand]
    private void DeleteModel(string model)
    {
        if (_isUpdating || !Models.Contains(model))
            return;

        using var _ = new UpdateGuard(this);

        var removed = _settings.Models.RemoveAll(id => id == model) > 0;
        Models.Remove(model);
        if (Model == model)
            Model = Models.FirstOrDefault() ?? string.Empty;
        else if (removed)
            _context.SaveSettingStorage<Settings>();
    }

    [RelayCommand]
    private void EditPrompt()
    {
        var dialog = _context.GetPromptEditWindow(Main.Prompts);

        if (dialog.ShowDialog() == true)
        {
            // 保存更新后的 Prompts
            _settings.Prompts = [.. Main.Prompts.Select(p => p.Clone())];
            _context.SaveSettingStorage<Settings>();

            // 更新选中项
            Main.SelectedPrompt = Main.Prompts.FirstOrDefault(p => p.IsEnabled);
        }
    }

    [RelayCommand]
    private async Task EditAdditionalParametersAsync(FrameworkElement element)
    {
        if (Window.GetWindow(element) is not { } owner) return;
        var editor = new AdditionalParametersEditor(ApiMode, AdditionalParametersJson, _context.GetTranslation);
        var result = await new AdditionalParametersDialog(editor).ShowAsync(owner);
        if (result == ContentDialogResult.Primary && editor.ValueToSave is { } value)
            AdditionalParametersJson = value;
    }

    [RelayCommand]
    public async Task ValidateAsync()
    {
        try
        {
            await Main.ValidateApiAsync();

            ValidateResult = _context.GetTranslation("ValidationSuccess");
        }
        catch (Exception ex)
        {
            ValidateResult = _context.GetTranslation("ValidationFailure");
            _context.Logger.LogError(ex, _context.GetTranslation("ValidationFailure"));
        }
    }


    public void Dispose()
    {
        _disposed = true;
        RefreshModelsCommand.Cancel();
        PropertyChanged -= OnPropertyChanged;
    }

    // 辅助类和记录
    private readonly struct UpdateGuard : IDisposable
    {
        private readonly SettingsViewModel _viewModel;

        public UpdateGuard(SettingsViewModel viewModel)
        {
            _viewModel = viewModel;
            _viewModel._isUpdating = true;
        }

        public void Dispose() => _viewModel._isUpdating = false;
    }
}
