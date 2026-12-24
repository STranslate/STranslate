using STranslate.Plugin;
using System.Windows.Controls;

namespace STranslate.Controls;

/// <summary>
/// 仅在展开提示词列表时主动加载插件。首次绑定默认选项时不触发旧版插件的自动翻译。
/// </summary>
public class PromptComboBox : ComboBox
{
    public PromptComboBox() => SetResourceReference(StyleProperty, typeof(ComboBox));

    public event EventHandler? PromptChanged;

    protected override void OnDropDownOpened(EventArgs e)
    {
        if (DataContext is Service service && !service.TryInitialize())
            IsDropDownOpen = false;

        base.OnDropDownOpened(e);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        if (e.RemovedItems.Count > 0 && e.AddedItems.Count > 0)
            PromptChanged?.Invoke(this, EventArgs.Empty);
    }
}
