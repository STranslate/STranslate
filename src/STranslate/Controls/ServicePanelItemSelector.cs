using STranslate.Plugin;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Controls;

public class ServicePanelItemSelector : DataTemplateSelector
{
    public DataTemplate? NormalTemplate { get; set; }
    public DataTemplate? DictionaryTemplate { get; set; }
    public DataTemplate? TranslateTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is not Service service)
            return NormalTemplate;

        if (service.Supports<ITranslatePlugin>())
            return TranslateTemplate;
        if (service.Supports<IDictionaryPlugin>())
            return DictionaryTemplate;

        return NormalTemplate;
    }
}
