using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace STranslate.Plugin.Translate.OpenAI.ViewModel;

internal partial class AdditionalParametersEditor : ObservableObject
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly OpenAIApiMode _mode;
    private readonly Func<string, string> _translate;
    private JsonObject? _parameters;
    private string _draft;

    public AdditionalParametersEditor(OpenAIApiMode mode, string savedJson, Func<string, string> translate)
    {
        _mode = mode;
        _translate = translate;
        _draft = savedJson;
        Validate();
    }

    public string ModeName => _translate("STranslate_Plugin_Translate_OpenAI_ApiMode_" + _mode);

    public string Draft
    {
        get => _draft;
        set
        {
            if (SetProperty(ref _draft, value))
                Validate();
        }
    }

    [ObservableProperty] public partial string? Error { get; private set; }

    public bool CanSave => _parameters is not null;
    private bool CanFormat => CanSave && !string.IsNullOrWhiteSpace(Draft);

    // 空字符串表示清除，null 表示草稿无效，不能提交。
    internal string? ValueToSave => _parameters?.Count switch
    {
        null => null,
        0 => string.Empty,
        _ => Draft
    };

    private void Validate()
    {
        try
        {
            _parameters = OpenAIProtocol.ParseAdditionalParameters(_mode, Draft, _translate);
            Error = null;
        }
        catch (FormatException ex)
        {
            _parameters = null;
            Error = ex.Message;
        }
        OnPropertyChanged(nameof(CanSave));
        FormatJsonCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanFormat))]
    private void FormatJson() => Draft = _parameters!.ToJsonString(IndentedJson);
}
