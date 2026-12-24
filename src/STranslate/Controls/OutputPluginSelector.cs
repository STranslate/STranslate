using STranslate.Plugin;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Controls;

public class OutputPluginSelector : DataTemplateSelector
{
    public DataTemplate? DictionaryTemplate { get; set; }

    public DataTemplate? TranslateTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is not Service service)
            return TranslateTemplate;

        if (service.Supports<IDictionaryPlugin>())
            return DictionaryTemplate;
        if (service.Supports<ITranslatePlugin>())
            return TranslateTemplate;

        return base.SelectTemplate(item, container);
    }
}
