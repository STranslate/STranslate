using STranslate.Plugin;
using STranslate.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;

namespace STranslate.Converters;

/// <summary>
/// 判断「设为图片翻译 OCR 服务」菜单项是否可见。
/// 仅在 OCR 页打开当前服务的菜单时查询实际能力，构建列表不加载插件。
/// </summary>
public class ImTranOcrEligibilityConverter : MarkupExtension, IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        return values is [ICommand, Service service, true] && OcrService.SupportsBoxPoints(service)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => Array.Empty<object>();

    public override object ProvideValue(IServiceProvider serviceProvider) => this;
}
