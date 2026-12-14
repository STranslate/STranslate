using STranslate.Core;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Markup;

namespace STranslate.Converters;

/// <summary>
/// 图标控件按自身 DPI 选择规格。直接绑定 Image.Source 时可用参数指定解码像素数。
/// </summary>
public class ImagePathToSourceConverter : MarkupExtension, IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var file = PluginIconCache.FileAt(value as string);
        // 同路径覆盖也会触发 Service.IconPath 通知。独立的文件描述让依赖属性收到这次更新。
        if (targetType == typeof(FileInfo)) return file;
        var pixels = int.TryParse(parameter?.ToString(), out var size) && size > 0 ? size : 32;
        return PluginIconCache.Shared.Load(file, pixels);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();

    public override object ProvideValue(IServiceProvider serviceProvider) => this;
}
