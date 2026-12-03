using System.Collections.Specialized;
using System.Windows.Controls;

namespace STranslate.Plugin.ModelSelection;

// WPF 在更换 ItemsSource 时会清空编辑框。目录刷新时保留用户输入及光标位置。
internal sealed class ModelComboBox : ComboBox
{
    internal bool IsUpdatingItems { get; private set; }

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        var editor = Template?.FindName("PART_EditableTextBox", this) as TextBox;
        var text = Text;
        var start = editor?.SelectionStart ?? 0;
        var length = editor?.SelectionLength ?? 0;
        IsUpdatingItems = true;
        try
        {
            base.OnItemsChanged(e);
            if (Text != text)
                SetCurrentValue(TextProperty, text);
            editor?.Select(start, length);
        }
        finally
        {
            IsUpdatingItems = false;
        }
    }
}
