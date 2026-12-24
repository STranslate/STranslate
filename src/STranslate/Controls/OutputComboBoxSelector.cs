using STranslate.Plugin;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Controls;

public class OutputComboBoxSelector : DataTemplateSelector
{
    public DataTemplate? EmptyTemplate { get; set; }

    public DataTemplate? ComboBoxTemplate { get; set; }

    public DataTemplate? SharedPromptTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is not Service service)
            return EmptyTemplate;

        if (service.Supports<ISharedPromptPlugin>())
            return SharedPromptTemplate;
        if (service.Supports<ILlm>())
            return ComboBoxTemplate;
        if (service.Supports<ITranslatePlugin>())
            return EmptyTemplate;

        return base.SelectTemplate(item, container);
    }
}
