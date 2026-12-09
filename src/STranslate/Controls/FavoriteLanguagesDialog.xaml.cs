using CommunityToolkit.Mvvm.ComponentModel;
using iNKORE.UI.WPF.Modern.Controls;
using STranslate.Core;
using STranslate.Plugin;
using System.Windows;

namespace STranslate.Controls;

public partial class FavoriteLanguagesDialog : ContentDialog
{
    private readonly List<LanguageChoice> _choices;

    public FavoriteLanguagesDialog(IEnumerable<DataProvider.LangEnumData> languages, LangEnum[]? favorites)
    {
        InitializeComponent();
        _choices = languages.Where(language => language.Value != LangEnum.Auto)
            .Select(language => new LanguageChoice(language) { IsSelected = favorites?.Contains(language.Value) == true })
            .ToList();
        Languages.ItemsSource = _choices;
    }

    public LangEnum[] SelectedLanguages => _choices.Where(choice => choice.IsSelected)
        .Select(choice => choice.Language.Value).ToArray();

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        foreach (var choice in _choices)
            choice.IsSelected = false;
    }

    private sealed partial class LanguageChoice(DataProvider.LangEnumData language) : ObservableObject
    {
        public DataProvider.LangEnumData Language { get; } = language;
        [ObservableProperty] public partial bool IsSelected { get; set; }
    }
}
