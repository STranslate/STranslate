using STranslate.Core;
using STranslate.Plugin;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class SharedPromptPickerTests
{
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
                    box.DataContext = new { Plugin = new { PromptSelection = selection } };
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
