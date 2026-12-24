using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using STranslate.Helpers;
using STranslate.Plugin;
using STranslate.ViewModels;
using System.ComponentModel;

namespace STranslate.Views;

public partial class WelcomeSetupWindow
{
    private readonly WelcomeSetupViewModel _viewModel;
    private readonly IServiceScope _serviceScope;

    public WelcomeSetupWindow()
    {
        _serviceScope = Ioc.Default.CreateScope();
        try
        {
            _viewModel = _serviceScope.ServiceProvider.GetRequiredService<WelcomeSetupViewModel>();
            DataContext = _viewModel;

            InitializeComponent();
        }
        catch
        {
            _serviceScope.Dispose();
            throw;
        }
    }

    private void OnOcrOptionsOpened(object sender, EventArgs e) =>
        _viewModel.RefreshOcrServiceOptions(queryCapabilities: true);

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.SaveAll();
        base.OnClosing(e);

        if (!e.Cancel)
        {
            // 先解除服务集合订阅和控件绑定，再拆除模板，避免密码框卸载时回写空值。
            SettingsWindow.RunWithNavigationProtection((INavigation)App.Current, () =>
            {
                _viewModel.Dispose();
                ModernWindowLifecycle.DetachModernWindowStyle(this);
            });
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // 作用域释放时重复调用 Dispose 是安全的。
        ModernWindowLifecycle.Release(this, _serviceScope.Dispose);
        base.OnClosed(e);
    }
}
