using System.Windows;
using System.Windows.Controls;

namespace STranslate.Controls;

public sealed class HeaderActionTemplateSelector : DataTemplateSelector
{
    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
        => item is string action && container is FrameworkElement element
            ? element.TryFindResource(action) as DataTemplate
            : null;
}
