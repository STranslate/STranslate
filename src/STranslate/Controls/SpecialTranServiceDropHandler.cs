using CommunityToolkit.Mvvm.ComponentModel;
using GongSolutions.Wpf.DragDrop;
using GongSolutions.Wpf.DragDrop.Utilities;
using STranslate.Plugin;
using STranslate.Services;
using STranslate.ViewModels.Pages;
using System.Windows;

namespace STranslate.Controls;

public class ReplaceServiceDropHandler : IDropTarget
{
    public void DragOver(IDropInfo dropInfo)
    {
        // 检查拖拽的数据是否为 Service 类型
        if (dropInfo.Data is Service)
        {
            dropInfo.Effects = DragDropEffects.Copy;
            dropInfo.DropTargetAdorner = DropTargetAdorners.Highlight;
        }
        else
        {
            dropInfo.Effects = DragDropEffects.None;
        }
    }

    public void Drop(IDropInfo dropInfo)
    {
        // 处理放置操作
        if (dropInfo.Data is Service service)
        {
            // 找到包含 TranslateViewModel 的 DataContext
            var target = dropInfo.VisualTarget as FrameworkElement;
            while (target != null)
            {
                if (target.DataContext is TranslateViewModel viewModel)
                {
                    // 调用 ViewModel 的命令来设置替换服务
                    viewModel.ActiveReplaceCommand?.Execute(service);
                    break;
                }
                target = target.Parent as FrameworkElement;
                target ??= System.Windows.Media.VisualTreeHelper.GetParent(dropInfo.VisualTarget as DependencyObject) as FrameworkElement;
            }
        }
    }
}

public class ImTranServiceDropHandler : IDropTarget
{
    public void DragOver(IDropInfo dropInfo)
    {
        // 检查拖拽的数据是否为 Service 类型
        if (dropInfo.Data is Service)
        {
            dropInfo.Effects = DragDropEffects.Copy;
            dropInfo.DropTargetAdorner = DropTargetAdorners.Highlight;
        }
        else
        {
            dropInfo.Effects = DragDropEffects.None;
        }
    }

    public void Drop(IDropInfo dropInfo)
    {
        // 处理放置操作
        if (dropInfo.Data is Service service)
        {
            // 找到包含 TranslateViewModel 的 DataContext
            var target = dropInfo.VisualTarget as FrameworkElement;
            while (target != null)
            {
                if (target.DataContext is TranslateViewModel viewModel)
                {
                    // 调用 ViewModel 的命令来设置替换服务
                    viewModel.ActiveImTranCommand?.Execute(service);
                    break;
                }
                target = target.Parent as FrameworkElement;
                target ??= System.Windows.Media.VisualTreeHelper.GetParent(dropInfo.VisualTarget as DependencyObject) as FrameworkElement;
            }
        }
    }
}

[INotifyPropertyChanged]
public partial class ImTranOcrServiceDropHandler : DefaultDragHandler, IDropTarget
{
    public DataTemplate? ServicePreview { get; private set; }

    [ObservableProperty] public partial bool IsCoordinateHintVisible { get; private set; }

    public override void StartDrag(IDragInfo dragInfo)
    {
        base.StartDrag(dragInfo);
        ServicePreview = DragDropExtensions.GetCaptureScreenDataTemplate(dragInfo.VisualSourceItem, dragInfo.VisualSourceFlowDirection);
    }

    public void DragOver(IDropInfo dropInfo)
    {
        var service = dropInfo.Data as Service;
        var canDrop = OcrService.SupportsBoxPoints(service);
        IsCoordinateHintVisible = service != null && !canDrop;
        dropInfo.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        dropInfo.DropTargetAdorner = canDrop ? DropTargetAdorners.Highlight : null;
    }

    public void DragLeave(IDropInfo dropInfo) => IsCoordinateHintVisible = false;

    public override void DragDropOperationFinished(DragDropEffects operationResult, IDragInfo dragInfo)
    {
        IsCoordinateHintVisible = false;
        ServicePreview = null;
        base.DragDropOperationFinished(operationResult, dragInfo);
    }

    public void Drop(IDropInfo dropInfo)
    {
        if (dropInfo.Data is Service service && OcrService.SupportsBoxPoints(service))
        {
            var target = dropInfo.VisualTarget as FrameworkElement;
            while (target != null)
            {
                if (target.DataContext is OcrViewModel viewModel)
                {
                    viewModel.ActiveImTranOcrCommand?.Execute(service);
                    break;
                }
                target = target.Parent as FrameworkElement;
                target ??= System.Windows.Media.VisualTreeHelper.GetParent(dropInfo.VisualTarget as DependencyObject) as FrameworkElement;
            }
        }
    }
}
