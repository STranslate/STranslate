using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace STranslate.Controls;

public enum ResultAnimationTrigger { None, Visibility, Expansion }

/// <summary>
/// 预热时创建的行可能从未加载就被替换。仅在加载期间观察本行的依赖属性，避免全局属性描述符持有控件。
/// </summary>
public static class ResultAnimation
{
    public static readonly DependencyProperty TriggerProperty = DependencyProperty.RegisterAttached(
        "Trigger", typeof(ResultAnimationTrigger), typeof(ResultAnimation),
        new PropertyMetadata(ResultAnimationTrigger.None, OnTriggerChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(object), typeof(ResultAnimation), new PropertyMetadata(null, OnStateChanged));

    // 观察 Visibility 本身，避免反复隐藏和显示主窗口时重播所有结果行动画。
    private static readonly Binding VisibilityBinding = new(nameof(UIElement.Visibility)) { RelativeSource = RelativeSource.Self };
    private static readonly Binding ExpansionBinding = new(nameof(Expander.IsExpanded)) { RelativeSource = RelativeSource.TemplatedParent };

    public static ResultAnimationTrigger GetTrigger(DependencyObject element) =>
        (ResultAnimationTrigger)element.GetValue(TriggerProperty);

    public static void SetTrigger(DependencyObject element, ResultAnimationTrigger value) =>
        element.SetValue(TriggerProperty, value);

    private static void OnTriggerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        if (e.OldValue is not ResultAnimationTrigger.None)
        {
            element.Loaded -= OnLoaded;
            element.Unloaded -= OnUnloaded;
            BindingOperations.ClearBinding(element, StateProperty);
        }
        if (e.NewValue is ResultAnimationTrigger.None) return;
        element.Loaded += OnLoaded;
        element.Unloaded += OnUnloaded;
        if (element.IsLoaded) Attach(element);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Attach((FrameworkElement)sender);

    private static void OnUnloaded(object sender, RoutedEventArgs e) =>
        BindingOperations.ClearBinding((FrameworkElement)sender, StateProperty);

    private static void Attach(FrameworkElement element) =>
        element.SetBinding(StateProperty, GetTrigger(element) == ResultAnimationTrigger.Visibility
            ? VisibilityBinding : ExpansionBinding);

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var element = (FrameworkElement)d;
        if (e.NewValue is null or Visibility.Collapsed or Visibility.Hidden)
        {
            if (element.LayoutTransform is ScaleTransform { IsFrozen: false } previous)
                previous.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            element.ClearValue(FrameworkElement.LayoutTransformProperty);
            return;
        }

        // 初次加载和重新挂载直接匹配当前状态。面板只在变为可见时才需要缩放变换。
        var target = e.NewValue is false ? 0d : 1d;
        if (e.OldValue == null)
        {
            if (e.NewValue is bool) element.LayoutTransform = new ScaleTransform(1, target);
            return;
        }

        if (e.NewValue is Visibility.Visible) element.LayoutTransform = new ScaleTransform(1, 0);
        var scale = (ScaleTransform)element.LayoutTransform;
        var from = scale.ScaleY;
        scale.ScaleY = target;
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(target == 1 ? 300 : 200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }
}
