using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using STranslate.Helpers;
using STranslate.Services;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using static Windows.Win32.UI.Accessibility.UIA_CONTROLTYPE_ID;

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
    public void BrokenParentProvidersAreBoundedEvenIfTheyWrapEveryNode()
    {
        var a = new object();
        var b = new object();
        var count = 0;
        Assert.Null(UiaTextReader.FindSelectionSource(a, next =>
        {
            Assert.True(++count < 4);
            return next == a ? b : a;
        }, _ => false, _ => false));
        Assert.Equal(2, count);

        count = 0;
        Assert.Null(UiaTextReader.FindSelectionSource(a, _ =>
        {
            Assert.True(++count <= 64);
            return new object();
        }, _ => false, _ => false));
        Assert.Equal(63, count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlowDocumentHitStillChecksOriginalControl(bool blocked)
    {
        Window? window = null;
        nint hwnd = 0;
        System.Drawing.Point down = default, up = default;
        try
        {
            WpfUiCollection.Run(() =>
            {
                var paragraph = new Paragraph(new Run("verified selection"));
                var editor = new RichTextBox(new FlowDocument(paragraph)) { FontSize = 18, Height = 95 };
                window = new Window
                {
                    Content = new StackPanel { Children = { editor, new Slider(), new PasswordBox(), new GroupBox() } },
                    Width = 360, Height = 180, Left = -10000, Top = -10000,
                    ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
                    WindowStartupLocation = WindowStartupLocation.Manual
                };
                window.Show();
                editor.Selection.Select(paragraph.ContentStart, paragraph.ContentEnd);
                window.UpdateLayout();
                hwnd = new WindowInteropHelper(window).Handle;
                System.Drawing.Point At(TextPointer pointer, LogicalDirection direction)
                {
                    var rect = pointer.GetCharacterRect(direction);
                    var p = editor.PointToScreen(new Point(rect.X, rect.Y + rect.Height / 2));
                    return new((int)p.X, (int)p.Y);
                }
                down = At(paragraph.ContentStart, LogicalDirection.Forward);
                up = At(paragraph.ContentEnd, LogicalDirection.Backward);
            });
            window!.Dispatcher.Invoke(() => Assert.True(window.IsLoaded), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.True(up.X > down.X);
            var automation = (IUIAutomation)new CUIAutomation();
            var root = automation.ElementFromHandle(new HWND(hwnd));
            IUIAutomationElement Find(UIA_CONTROLTYPE_ID type) => root.FindFirst(TreeScope.TreeScope_Descendants,
                automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, (int)type));
            var document = Find(UIA_DocumentControlTypeId);
            var origin = blocked ? Find(UIA_SliderControlTypeId) : document;
            Assert.NotNull(origin);
            Assert.Equal("verified selection", UiaTextReader.ReadSelection(automation, document));
            var gesture = new SelectionGesture(down, up, 0, Environment.TickCount64);
            var hits = new List<System.Drawing.Point>();
            using var timeout = new CancellationTokenSource(500);
            var match = MouseSelectionProbe.InspectAt(gesture, null, timeout.Token, automation, (point, cache) =>
            {
                hits.Add(point);
                if (point == up)
                {
                    Assert.True(gesture.CanStartLookup());
                    Thread.Sleep(SelectionGesture.StartLimitMs + 20);
                    return document.BuildUpdatedCache(cache);
                }
                Assert.False(gesture.CanStartLookup());
                return origin.BuildUpdatedCache(cache);
            });
            Assert.Equal([up, down], hits);
            Assert.Equal(!blocked, match != null);
            Assert.Null(match?.Text);
            if (blocked) return;

            // 真实文档留有相同选区。只改变另一端的控件，预览和点击都必须复核归属。
            var gap = Find(UIA_GroupControlTypeId);
            var password = Find(UIA_EditControlTypeId);
            Assert.NotNull(gap);
            Assert.True(password.CurrentIsPassword);
            var protectedResult = UiaTextReader.ReadSelectionResult(automation, password);
            Assert.Null(protectedResult.Text);
            Assert.False(protectedResult.CanFallback);
            var request = MouseSelectionProbe.CreateCache(automation);
            Assert.True(MouseSelectionProbe.Resolve(automation, gap.BuildUpdatedCache(request), request, default).AllowsStartLookup);
            foreach (var reverse in new[] { false, true })
            {
                var drag = reverse ? gesture with { Down = up, Up = down } : gesture;
                SelectionMatch? Inspect(IUIAutomationElement other, SelectionProof? expected = null) =>
                    MouseSelectionProbe.InspectAt(drag with { ReleasedAt = Environment.TickCount64 }, expected, default,
                        automation, (point, cache) => (point == down ? document : other).BuildUpdatedCache(cache));

                var preview = Inspect(gap);
                Assert.NotNull(preview);
                Assert.Null(preview.Text);
                Assert.Equal("verified selection", Inspect(gap, preview.Proof)?.Text);
                Assert.Null(Inspect(password));
                Assert.Null(Inspect(password, preview.Proof));
            }
        }
        finally { WpfUiCollection.Run(() => window?.Close()); }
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
            richTextBox.Document.Blocks.Add(new BlockUIContainer(new Slider { Minimum = 0, Maximum = 10, Value = 2 }));
            window = new Window
            {
                Content = richTextBox,
                Width = 400,
                Height = 300,
                ShowActivated = false,
                ShowInTaskbar = false, Opacity = 0,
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
            // Show 返回时首帧可能仍在排队。等控件加载并完成首次布局后才跨线程请求自动化提供程序。
            window!.Dispatcher.Invoke(() =>
            {
                Assert.True(window.IsLoaded);
                Assert.True(window.IsVisible);
                Assert.NotEqual(0, hwnd);
                Assert.Equal(hwnd, new WindowInteropHelper(window).Handle);
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var automation = (IUIAutomation)new CUIAutomation();
            var root = automation.ElementFromHandle(new HWND(hwnd));
            IUIAutomationElement FindControl(IUIAutomationElement parent, UIA_CONTROLTYPE_ID type)
            {
                var condition = automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, (int)type);
                return parent.FindFirst(TreeScope.TreeScope_Descendants, condition);
            }

            // 只在 RichTextBox 内查找，避免找到窗口标题栏上的按钮。
            var document = FindControl(root, UIA_DocumentControlTypeId);
            Assert.NotNull(document);
            var button = FindControl(document, UIA_ButtonControlTypeId);
            var row = FindControl(document, UIA_DataItemControlTypeId);
            Assert.NotNull(button);
            Assert.NotNull(row);
            var cell = automation.ControlViewWalker.GetFirstChildElement(row);
            Assert.NotNull(cell);

            Assert.Equal(selection, UiaTextReader.ReadSelection(automation, button));
            Assert.Null(UiaTextReader.ReadSelection(automation, cell));

            // 图标探测与快捷键路径不同。必须在外层仍有选区时验证新路径的两个边界。
            var slider = FindControl(document, UIA_SliderControlTypeId);
            Assert.NotNull(slider);
            var cache = MouseSelectionProbe.CreateCache(automation);
            MouseSelectionProbe.SourcePath<IUIAutomationElement> Resolve(IUIAutomationElement element) =>
                MouseSelectionProbe.Resolve(automation, element.BuildUpdatedCache(cache), cache, default);
            Assert.Null(UiaTextReader.ReadSelection(automation, slider));
            Assert.True(UiaTextReader.ReadSelectionResult(automation, slider).CanFallback);

            // 起点、落点均使用实际界面自动化（UI Automation）元素，外层选区仍保留。
            var destination = Resolve(document);
            Assert.NotNull(destination.Source);
            Assert.True(destination.AcceptsOrigin(destination, (a, b) => automation.CompareElements(a, b)));
            foreach (var control in new[] { slider, button, cell })
            {
                var from = Resolve(control);
                Assert.Null(from.Source);
                Assert.False(from.AllowsStartLookup);
                Assert.False(destination.AcceptsOrigin(from, (a, b) => automation.CompareElements(a, b)));
            }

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
