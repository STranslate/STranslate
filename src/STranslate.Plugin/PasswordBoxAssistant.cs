using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace STranslate.Plugin;

/// <summary>
///     Databind the Password Property of a WPF PasswordBox
///     Source <see href="https://www.wpftutorial.net/PasswordBox.html" />
///     1. 处理 PasswordBox 无法绑定 Password 属性的问题
///     2. 处理导航时 PasswordBox 内容丢失的问题
/// </summary>
public static class PasswordBoxAssistant
{
    /// <summary>
    /// Password
    /// </summary>
    public static readonly DependencyProperty PasswordProperty = DependencyProperty.RegisterAttached("Password",
        typeof(string), typeof(PasswordBoxAssistant),
        new FrameworkPropertyMetadata(
            string.Empty,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnPasswordPropertyChanged,
            null,
            false,
            UpdateSourceTrigger.LostFocus)
        );

    /// <summary>
    /// Attach
    /// </summary>
    public static readonly DependencyProperty AttachProperty = DependencyProperty.RegisterAttached("Attach",
        typeof(bool), typeof(PasswordBoxAssistant), new PropertyMetadata(false, Attach));

    private static readonly DependencyProperty IsUpdatingProperty = DependencyProperty.RegisterAttached("IsUpdating",
        typeof(bool),
        typeof(PasswordBoxAssistant));

    /// <summary>
    /// SetAttach
    /// </summary>
    /// <param name="dp"></param>
    /// <param name="value"></param>
    public static void SetAttach(DependencyObject dp, bool value)
    {
        dp.SetValue(AttachProperty, value);
    }

    /// <summary>
    /// GetAttach
    /// </summary>
    /// <param name="dp"></param>
    /// <returns></returns>
    public static bool GetAttach(DependencyObject dp)
    {
        return (bool)dp.GetValue(AttachProperty);
    }

    /// <summary>
    /// GetPassword
    /// </summary>
    /// <param name="dp"></param>
    /// <returns></returns>
    public static string GetPassword(DependencyObject dp)
    {
        return (string)dp.GetValue(PasswordProperty);
    }

    /// <summary>
    /// SetPassword
    /// </summary>
    /// <param name="dp"></param>
    /// <param name="value"></param>
    public static void SetPassword(DependencyObject dp, string value)
    {
        dp.SetValue(PasswordProperty, value);
    }

    private static bool GetIsUpdating(DependencyObject dp)
    {
        return (bool)dp.GetValue(IsUpdatingProperty);
    }

    private static void SetIsUpdating(DependencyObject dp, bool value)
    {
        dp.SetValue(IsUpdatingProperty, value);
    }

    private static void OnPasswordPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox) return;

        passwordBox.PasswordChanged -= PasswordChanged;

        if (!GetIsUpdating(passwordBox)) passwordBox.Password = (string)e.NewValue;
        passwordBox.PasswordChanged += PasswordChanged;
    }

    private static void Attach(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox) return;

        if ((bool)e.OldValue) passwordBox.PasswordChanged -= PasswordChanged;

        if ((bool)e.NewValue) passwordBox.PasswordChanged += PasswordChanged;
    }

    private static void PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox || GetIsUpdating(passwordBox)) return;

        // WPF 导航会清空密码框。只阻止当前控件的递归事件，不能吞掉另一窗口的输入。
        SetIsUpdating(passwordBox, true);
        try
        {
            if (Application.Current is INavigation { IsNavigated: true })
                passwordBox.Password = GetPassword(passwordBox);
            else
                SetPassword(passwordBox, passwordBox.Password);
        }
        finally
        {
            SetIsUpdating(passwordBox, false);
        }
    }
}
