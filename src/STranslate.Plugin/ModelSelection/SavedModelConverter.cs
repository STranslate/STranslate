using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace STranslate.Plugin.ModelSelection;

internal sealed class SavedModelConverter : MarkupExtension, IMultiValueConverter
{
    public override object ProvideValue(IServiceProvider serviceProvider) => this;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string id, IReadOnlySet<string> saved] && saved.Contains(id);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
