using GongSolutions.Wpf.DragDrop;
using STranslate.Controls;
using STranslate.Plugin;
using STranslate.ViewModels.Pages;
using STranslate.Views.Pages;
using System.Collections;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using DragDrop = GongSolutions.Wpf.DragDrop.DragDrop;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class OcrDragDropHintTests
{
    [Fact]
    public void OpenAiHintWrapsAbovePreviewAndClearsOnLeaveAndCancel()
    {
        WpfUiCollection.Run(() =>
        {
            using var viewModel = new OcrViewModel(null!);
            var page = new OcrPage(viewModel);
            var panel = Assert.IsType<ServicePanel>(page.FindName("ServicePanel"));
            var slot = Assert.IsType<Grid>(page.FindName("ImageTranslateOcrSlot"));
            var handler = Assert.IsType<ImTranOcrServiceDropHandler>(DragDrop.GetDragHandler(panel));
            Assert.Same(DragDrop.GetDropHandler(slot), handler);

            using var service = new Service { Plugin = new Plugin.Ocr.OpenAI.Main() };
            var card = new Border { DataContext = service, Background = Brushes.White, Width = 220, Height = 60 };
            Layout(card);
            var dragInfo = new DragInfo(card, card, MouseButton.Left, _ => default);
            handler.StartDrag(dragInfo);
            Assert.Same(service, dragInfo.Data);
            var template = DragDrop.GetDragAdornerTemplate(panel);
            var preview = new ContentPresenter { Content = service, ContentTemplate = template };
            preview.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(Path.Combine(AppContext.BaseDirectory, "Languages", "en.xaml"))
            });
            Layout(preview);
            Assert.Equal(card.ActualHeight, preview.ActualHeight);

            var dropInfo = new FakeDropInfo(service);
            handler.DragOver(dropInfo);
            Layout(preview);
            Assert.Equal(DragDropEffects.None, dropInfo.Effects);
            Assert.Null(dropInfo.DropTargetHintAdorner);
            var hint = Assert.IsType<TextBlock>(template.FindName("CoordinateHint", preview));
            var snapshot = Assert.IsType<ContentPresenter>(template.FindName("ServiceSnapshot", preview));
            Assert.Equal(preview.FindResource("ImTranOcrServiceUnsupported"), hint.Text);
            var lastCharacter = hint.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
            Assert.True(lastCharacter.Top > 0);
            Assert.True(lastCharacter.Bottom <= hint.ActualHeight + 1);
            Assert.True(hint.TranslatePoint(lastCharacter.BottomLeft, snapshot).Y < 0);
            Assert.Equal(card.ActualHeight, snapshot.ActualHeight);

            handler.DragLeave(dropInfo);
            Layout(preview);
            Assert.Equal(card.ActualHeight, preview.ActualHeight);

            handler.DragOver(dropInfo);
            handler.DragDropOperationFinished(DragDropEffects.None, dragInfo);
            Assert.False(handler.IsCoordinateHintVisible);
            Assert.Null(handler.ServicePreview);
        });
    }

    [Fact]
    public void DragOverSupportedOcrHighlightsTargetWithoutHint()
    {
        using var service = new Service { Plugin = new Plugin.Ocr.Google.Main() };
        var handler = new ImTranOcrServiceDropHandler();
        var dropInfo = new FakeDropInfo(service);

        handler.DragOver(dropInfo);

        Assert.Equal(DragDropEffects.Copy, dropInfo.Effects);
        Assert.Equal(DropTargetAdorners.Highlight, dropInfo.DropTargetAdorner);
        Assert.False(handler.IsCoordinateHintVisible);
    }

    [Fact]
    public void UnrelatedDragDoesNotShowOcrHint()
    {
        var handler = new ImTranOcrServiceDropHandler();
        var dropInfo = new FakeDropInfo(new object());

        handler.DragOver(dropInfo);

        Assert.Equal(DragDropEffects.None, dropInfo.Effects);
        Assert.False(handler.IsCoordinateHintVisible);
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        element.Arrange(new Rect(element.DesiredSize));
        element.UpdateLayout();
    }

    private sealed class FakeDropInfo(object data) : IDropInfo
    {
        public object Data { get; set; } = data;
        public IDragInfo DragInfo => throw new NotSupportedException();
        public Point DropPosition => default;
        public Type DropTargetAdorner { get; set; } = null!;
        public Type DropTargetHintAdorner { get; set; } = null!;
        public DropHintState DropTargetHintState { get; set; }
        public string DropHintText { get; set; } = string.Empty;
        public DragDropEffects Effects { get; set; }
        public int InsertIndex => 0;
        public int UnfilteredInsertIndex => 0;
        public IEnumerable TargetCollection => Array.Empty<object>();
        public object TargetItem => null!;
        public CollectionViewGroup TargetGroup => null!;
        public ScrollViewer TargetScrollViewer => null!;
        public ScrollingMode TargetScrollingMode => default;
        public UIElement VisualTarget => null!;
        public UIElement VisualTargetItem => null!;
        public Orientation VisualTargetOrientation => default;
        public FlowDirection VisualTargetFlowDirection => default;
        public string DestinationText { get; set; } = string.Empty;
        public string EffectText { get; set; } = string.Empty;
        public RelativeInsertPosition InsertPosition => default;
        public DragDropKeyStates KeyStates => default;
        public bool NotHandled { get; set; }
        public bool IsSameDragDropContextAsSource => false;
        public EventType EventType => default;
        public bool AcceptChildItem { get; set; }
    }
}
