using STranslate.Controls;
using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class SharedPromptPickerTests
{
    [Fact]
    public void TransferDialogSelectsSameNameRowsIndependentlyAndKeepsSourceOrder()
    {
        WpfUiCollection.Run(() =>
        {
            PromptLibrary.TransferTemplate[] templates =
            [
                new() { Name = "同名", Kind = PromptKind.Text, Messages = [new("user", "一")] },
                new() { Name = "同名", Kind = PromptKind.Text, Messages = [new("user", "二")] },
                new() { Name = "同名", Kind = PromptKind.Ocr, Messages = [new("user", "三")] }
            ];
            var dialog = new PromptSelectionDialog<PromptLibrary.TransferTemplate>(templates);
            var toggle = dialog.SelectAllBox;
            var list = dialog.TemplateList;
            list.Resources["Translate"] = "文本翻译";
            list.Resources["Ocr"] = "文本识别";
            list.Measure(new Size(400, 250));
            list.Arrange(new Rect(0, 0, 400, 250));
            list.UpdateLayout();
            var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var last = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(2);
            Assert.Equal("文本翻译", Utilities.FindVisualChild<TextBlock>(first, "KindLabel")?.Text);
            Assert.Equal("文本识别", Utilities.FindVisualChild<TextBlock>(last, "KindLabel")?.Text);
            Assert.True(toggle.IsChecked);
            Assert.True(dialog.IsPrimaryButtonEnabled);
            Assert.Equal(templates, dialog.SelectedTemplates);

            static void Toggle(CheckBox box) => ((IToggleProvider)new CheckBoxAutomationPeer(box)).Toggle();
            Toggle(toggle);
            Assert.False(toggle.IsChecked);
            Assert.False(dialog.IsPrimaryButtonEnabled);
            Assert.Empty(dialog.SelectedTemplates);

            Toggle(Assert.IsType<CheckBox>(Utilities.FindVisualChild<CheckBox>(last)));
            Toggle(Assert.IsType<CheckBox>(Utilities.FindVisualChild<CheckBox>(first)));
            Assert.Null(toggle.IsChecked);
            Assert.True(dialog.IsPrimaryButtonEnabled);
            Assert.Equal([templates[0], templates[2]], dialog.SelectedTemplates);

            Toggle(toggle);
            Assert.True(toggle.IsChecked);
            Assert.Equal(templates, dialog.SelectedTemplates);
        });
    }

    [Fact]
    public void DeletePickerStartsEmptyAndUpdatesImpactForTheSelectedIds()
    {
        WpfUiCollection.Run(() =>
        {
            SharedPrompt[] templates =
            [
                new("text", "同名", PromptKind.Text, [new("user", "翻译")]),
                new("ocr", "同名", PromptKind.Ocr, [new("user", "识别")])
            ];
            var dialog = new PromptSelectionDialog<SharedPrompt>(templates, selectAll: false,
                describeSelection: selected => string.Join(", ", selected.Select(p => p.Id)));
            Assert.False(dialog.IsPrimaryButtonEnabled);
            Assert.Empty(dialog.SelectedTemplates);
            Assert.Equal(Visibility.Collapsed, dialog.DetailsPanel.Visibility);

            dialog.TemplateList.SelectedItems.Add(templates[1]);
            Assert.True(dialog.IsPrimaryButtonEnabled);
            Assert.Equal("ocr", dialog.DetailsText.Text);
            Assert.Equal(Visibility.Visible, dialog.DetailsPanel.Visibility);

            dialog.TemplateList.SelectAll();
            Assert.Equal("text, ocr", dialog.DetailsText.Text);
            dialog.TemplateList.UnselectAll();
            Assert.False(dialog.IsPrimaryButtonEnabled);
            Assert.Equal(Visibility.Collapsed, dialog.DetailsPanel.Visibility);
        });
    }

    [Fact]
    public void SavingSelectedPromptKeepsBothPickersOnTheUpdatedItem()
    {
        WpfUiCollection.Run(() =>
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var library = new PromptLibrary(Path.Combine(directory.FullName, "prompts.json"));
                using var first = new ServicePromptSelection(library, "first", PromptKind.Text);
                using var second = new ServicePromptSelection(library, "second", PromptKind.Text);
                var resources = (ResourceDictionary)Application.LoadComponent(
                    new Uri("/STranslate;component/Controls/OutputControl.xaml", UriKind.Relative));
                var template = (DataTemplate)resources["SharedPromptTemplate"];
                ComboBox CreatePicker(ServicePromptSelection selection)
                {
                    var box = (ComboBox)template.LoadContent();
                    box.DataContext = new { InitializedPlugin = new { PromptSelection = selection } };
                    return box;
                }

                var firstBox = CreatePicker(first);
                var secondBox = CreatePicker(second);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var original = first.SelectedPrompt;
                var firstOption = Assert.IsType<PromptOption>(firstBox.SelectedItem);
                var secondOption = Assert.IsType<PromptOption>(secondBox.SelectedItem);
                Assert.Equal(original.Id, firstOption.Id);
                Assert.Equal(original.Id, secondOption.Id);
                var firstSelectionChanges = 0;
                firstBox.SelectionChanged += (_, _) => firstSelectionChanges++;

                var edited = new SharedPrompt(original.Id, "新名称", PromptKind.Text, [new("user", "新正文")]);
                library.SaveTemplate(edited);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Same(firstOption, firstBox.SelectedItem);
                Assert.Same(secondOption, secondBox.SelectedItem);
                Assert.Equal(edited.Name, firstOption.Name);
                Assert.Equal(edited.Name, secondOption.Name);
                Assert.Equal(edited.Name, firstBox.Text);
                Assert.Equal(edited.Name, secondBox.Text);
                Assert.Equal(0, firstSelectionChanges);
                Assert.Same(edited, first.SelectedPrompt);

                var copy = new SharedPrompt("copy", "服务副本", PromptKind.Text, edited.Messages);
                library.SaveTemplate(copy, "first");
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal(copy.Id, firstBox.SelectedValue);
                Assert.Same(secondOption, secondBox.SelectedItem);
                library.Delete(copy);
                Assert.Equal(original.Id, firstBox.SelectedValue);
            }
            finally { directory.Delete(true); }
        });
    }
}
