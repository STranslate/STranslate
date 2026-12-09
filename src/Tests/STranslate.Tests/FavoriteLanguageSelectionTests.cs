using STranslate.Core;
using STranslate.Controls;
using STranslate.Plugin;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class FavoriteLanguageSelectionTests
{
    [Fact]
    public void DialogEditsFavoritesWithoutChangingTheSavedSelection()
    {
        WpfUiCollection.Run(() =>
        {
            LangEnum[] saved = [LangEnum.English];
            var languages = Enum.GetValues<LangEnum>()
                .Select(value => new DataProvider.LangEnumData { Value = value }).ToList();
            var dialog = new FavoriteLanguagesDialog(languages, saved);
            Assert.Equal(saved, dialog.SelectedLanguages);
            Assert.Equal(languages.Count - 1, dialog.Languages.Items.Count);

            dialog.ClearButton.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(dialog.SelectedLanguages);
            var checkBox = (CheckBox)dialog.Languages.ItemTemplate.LoadContent();
            checkBox.DataContext = dialog.Languages.Items[0];
            checkBox.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            Assert.Equal([LangEnum.ChineseSimplified], dialog.SelectedLanguages);
            Assert.Equal([LangEnum.English], saved);
        });
    }

    [Fact]
    public void ComboBoxPreservesCurrentLanguageAcrossFilteringAndExternalChanges()
    {
        WpfUiCollection.Run(() =>
        {
            var settings = new Settings { SourceLang = LangEnum.French };
            var languages = Enum.GetValues<LangEnum>()
                .Select(value => new DataProvider.LangEnumData { Value = value }).ToList();
            var combo = (ComboBox)XamlReader.Parse("""
                <ComboBox xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:cnvt="clr-namespace:STranslate.Converters;assembly=STranslate"
                    ItemsSource="{cnvt:LanguageOptions Settings.SourceLang}"
                    SelectedValue="{Binding Settings.SourceLang}" SelectedValuePath="Value" />
                """);
            combo.DataContext = new { Settings = settings, DataProvider = new { LangEnums = languages } };
            void FlushBindings() => combo.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            FlushBindings();
            Assert.Equal(languages.Count, combo.Items.Count);
            settings.FavoriteLanguages = [LangEnum.English];
            FlushBindings();
            Assert.Equal(LangEnum.French, combo.SelectedValue);
            Assert.Equal(3, combo.Items.Count);

            settings.SourceLang = LangEnum.Korean;
            FlushBindings();
            Assert.Equal(LangEnum.Korean, combo.SelectedValue);
            Assert.Equal(3, combo.Items.Count);

            combo.SelectedItem = languages.Single(language => language.Value == LangEnum.English);
            FlushBindings();
            Assert.Equal(LangEnum.English, settings.SourceLang);
            Assert.Equal(2, combo.Items.Count);
            Assert.Equal(LangEnum.English, combo.SelectedValue);
            settings.FavoriteLanguages = [];
            FlushBindings();
            Assert.Equal(languages.Count, combo.Items.Count);
            Assert.Equal(LangEnum.English, combo.SelectedValue);
        });
    }
}
