using iNKORE.UI.WPF.Modern.Controls;
using STranslate.Plugin.Translate.OpenAI.ViewModel;

namespace STranslate.Plugin.Translate.OpenAI.View;

public partial class AdditionalParametersDialog : ContentDialog
{
    internal AdditionalParametersDialog(AdditionalParametersEditor editor)
    {
        InitializeComponent();
        DataContext = editor;
        Opened += (_, _) => JsonEditor.Focus();
    }
}
