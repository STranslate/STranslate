using Microsoft.Extensions.Logging;
using STranslate.Plugin;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.ViewModels;

internal static class ServiceSettingUI
{
    public static Control? Create(Service? service, Action retry)
    {
        if (service == null)
            return null;

        if (service.TryInitialize() && service.InitializedPlugin is { } plugin)
        {
            try
            {
                return plugin.GetSettingUI();
            }
            catch (Exception ex)
            {
                service.Logger?.LogError(ex, "创建服务 {ServiceID} 的配置界面失败。", service.ServiceID);
            }
        }

        // 保持选中项和原配置，只有点击重试才重新加载。
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Left };
        button.SetResourceReference(ContentControl.ContentProperty, "Retry");
        button.SetResourceReference(FrameworkElement.ToolTipProperty, "PluginMarketLoadError");
        button.Click += (_, _) => retry();
        return button;
    }
}
