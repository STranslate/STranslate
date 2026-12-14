using STranslate.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace STranslate.Controls;

/// <summary>本地图标在预热布局时即可使用，市场图标仅在控件加载后异步请求。</summary>
public sealed class PluginIcon : Image
{
    public static readonly DependencyProperty FileProperty = DependencyProperty.Register(
        nameof(File), typeof(FileInfo), typeof(PluginIcon), new PropertyMetadata(null, OnLocationChanged));

    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(PluginIcon), new PropertyMetadata(null, OnLocationChanged));

    public FileInfo? File
    {
        get => (FileInfo?)GetValue(FileProperty);
        set => SetValue(FileProperty, value);
    }

    public string? Url
    {
        get => (string?)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    private int _pixels;
    private int _request;

    public PluginIcon()
    {
        Loaded += (_, _) => Refresh(VisualTreeHelper.GetDpi(this), force: Url != null);
        Unloaded += (_, _) => _request++;
    }

    private static void OnLocationChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var icon = (PluginIcon)sender;
        icon.Refresh(VisualTreeHelper.GetDpi(icon), force: true);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Refresh(newDpi);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        Refresh(VisualTreeHelper.GetDpi(this));
        return base.MeasureOverride(constraint);
    }

    private void Refresh(DpiScale dpi, bool force = false)
    {
        var width = double.IsNaN(Width) ? 0 : Width * dpi.DpiScaleX;
        var height = double.IsNaN(Height) ? 0 : Height * dpi.DpiScaleY;
        var pixels = (int)Math.Ceiling(Math.Max(width, height));
        if (!force && pixels == _pixels) return;
        _pixels = pixels;
        var request = ++_request;
        Source = PluginIconCache.Shared.Load(File, pixels);
        if (IsLoaded && Url != null && pixels > 0)
            _ = ShowRemoteAsync(new(this), Url, pixels, request);
    }

    private static async Task ShowRemoteAsync(WeakReference<PluginIcon> target, string url, int pixels, int request)
    {
        var image = await PluginIconCache.Shared.LoadRemoteAsync(url, pixels);
        // 滚动复用容器、移除控件或换屏后，旧请求不能覆盖新图标。
        if (target.TryGetTarget(out var icon) && request == icon._request)
            icon.Source = image;
    }
}
