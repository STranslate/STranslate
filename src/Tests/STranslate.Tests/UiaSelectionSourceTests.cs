using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using STranslate.Helpers;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class UiaSelectionSourceTests
{
    private sealed record Node(string Name, Node? Parent = null, bool Text = false, bool OwnSelection = false);

    private static Node? FindSource(Node start) => UiaTextReader.FindSelectionSource(
        start, node => node.Parent, node => node.Text, node => node.OwnSelection);

    [Fact]
    public void WebContainerOrButtonUsesEnclosingDocument()
    {
        // Chromium 网页中焦点常停在帖子容器或按钮上，选区由外层 Document 提供。
        var document = new Node("Document", Text: true);
        var post = new Node("Group", new Node("Group", document));
        var button = new Node("Button", post);

        Assert.Same(document, FindSource(post));
        Assert.Same(document, FindSource(button));
    }

    [Fact]
    public void FocusedTextElementUsesItsOwnSelection()
    {
        var edit = new Node("Edit", new Node("Document", Text: true), Text: true);

        Assert.Same(edit, FindSource(edit));
    }

    [Fact]
    public void ControlWithOwnSelectionStopsLookup()
    {
        // 焦点在 RichTextBox 内嵌表格的单元格上时，复制的是表格选区，不能读取外层残留的文字选区。
        var richTextBox = new Node("RichTextBox", Text: true);
        var dataGrid = new Node("DataGrid", richTextBox, OwnSelection: true);
        var cell = new Node("Cell", new Node("Row", dataGrid));

        Assert.Null(FindSource(cell));
    }

    [Fact]
    public void NoTextPatternReturnsNull()
    {
        Assert.Null(FindSource(new Node("Button", new Node("Window"))));
    }

    [Fact]
    public void RichTextBoxSelectionIsReadFromEmbeddedButtonButNotFromDataGridCell()
    {
        const string selection = "选区 🌍 — outer selection";
        Window? window = null;
        nint hwnd = 0;
        WpfUiCollection.Run(() =>
        {
            var paragraph = new Paragraph(new Run(selection));
            var dataGrid = new DataGrid
            {
                ItemsSource = new[] { new { Name = "cell" } },
                HeadersVisibility = DataGridHeadersVisibility.Column
            };
            var richTextBox = new RichTextBox(new FlowDocument(paragraph))
            {
                IsDocumentEnabled = true
            };
            richTextBox.Document.Blocks.Add(new BlockUIContainer(new Button { Content = "button" }));
            richTextBox.Document.Blocks.Add(new BlockUIContainer(dataGrid));
            window = new Window
            {
                Content = richTextBox,
                Width = 400,
                Height = 300,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000
            };
            window.Show();
            richTextBox.Selection.Select(paragraph.ContentStart, paragraph.ContentEnd);
            hwnd = new WindowInteropHelper(window).Handle;
        });

        try
        {
            var automation = (IUIAutomation)new CUIAutomation();
            var root = automation.ElementFromHandle(new HWND(hwnd));
            IUIAutomationElement FindControl(IUIAutomationElement parent, UIA_CONTROLTYPE_ID type)
            {
                var condition = automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, (int)type);
                return parent.FindFirst(TreeScope.TreeScope_Descendants, condition);
            }

            // 只在 RichTextBox 内查找，避免找到窗口标题栏上的按钮。
            var document = FindControl(root, UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId);
            Assert.NotNull(document);
            var button = FindControl(document, UIA_CONTROLTYPE_ID.UIA_ButtonControlTypeId);
            var row = FindControl(document, UIA_CONTROLTYPE_ID.UIA_DataItemControlTypeId);
            Assert.NotNull(button);
            Assert.NotNull(row);
            var cell = automation.ControlViewWalker.GetFirstChildElement(row);
            Assert.NotNull(cell);

            Assert.Equal(selection, UiaTextReader.ReadSelection(automation, button));
            Assert.Null(UiaTextReader.ReadSelection(automation, cell));

            WpfUiCollection.Run(() =>
            {
                var editor = (RichTextBox)window!.Content;
                editor.Selection.Select(editor.Document.ContentStart, editor.Document.ContentStart);
            });
            Assert.Null(UiaTextReader.ReadSelection(automation, document));
        }
        finally
        {
            WpfUiCollection.Run(() => window?.Close());
        }
    }
}
