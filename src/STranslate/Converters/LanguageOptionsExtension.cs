using STranslate.Core;
using STranslate.Plugin;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace STranslate.Converters;

public sealed class LanguageOptionsExtension(string selectedLanguagePath) : MarkupExtension, IMultiValueConverter
{
    public bool IncludeAuto { get; set; } = true;

    public override object ProvideValue(IServiceProvider serviceProvider) => new MultiBinding
    {
        Mode = BindingMode.OneWay,
        Converter = this,
        Bindings =
        {
            new Binding("DataProvider.LangEnums"),
            new Binding("Settings.FavoriteLanguages"),
            new Binding(selectedLanguagePath),
        },
    }.ProvideValue(serviceProvider);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not IReadOnlyList<DataProvider.LangEnumData> languages)
            return Binding.DoNothing;

        var favorites = values[1] as LangEnum[] ?? [];
        if (!favorites.Any(language => language != LangEnum.Auto && Enum.IsDefined(language)))
            return IncludeAuto ? languages : languages.Where(item => item.Value != LangEnum.Auto).ToList();

        var current = values[2] as LangEnum?;
        return languages.Where(item => item.Value == LangEnum.Auto
            ? IncludeAuto
            : item.Value == current || favorites.Contains(item.Value)).ToList();
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
