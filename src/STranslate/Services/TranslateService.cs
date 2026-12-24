using CommunityToolkit.Mvvm.ComponentModel;
using STranslate.Core;
using STranslate.Plugin;
using System.Windows;

namespace STranslate.Services;

public partial class TranslateService : BaseService
{
    private readonly ServiceSettings _serviceSettings;
    private readonly Internationalization _i18n;

    [ObservableProperty] public partial Service? ReplaceService { get; set; }
    [ObservableProperty] public partial Service? ImageTranslateService { get; set; }

    protected override ServiceType ServiceType => ServiceType.Translation;

    public TranslateService(
        PluginManager pluginManager,
        ServiceManager serviceManager,
        PluginService PluginService,
        ServiceSettings serviceSettings,
        Internationalization i18n
    ) : base(pluginManager, serviceManager, PluginService, serviceSettings, i18n)
    {
        _serviceSettings = serviceSettings;
        _i18n = i18n;

        // Ensure all service data have translation options
        foreach (var item in SvcSettingDatas)
        {
            item.Options ??= new TranslationOptions();
        }

        LoadPlugins<ITranslatePlugin>();
        LoadPlugins<IDictionaryPlugin>();
        LoadServices<ITranslatePlugin, IDictionaryPlugin>();
        InitialOtherService();
    }

    private void InitialOtherService()
    {
        ReplaceService = Services.FirstOrDefault(s => s.ServiceID == _serviceSettings.ReplaceSvcID);
        ImageTranslateService = Services.FirstOrDefault(s => s.ServiceID == _serviceSettings.ImageTranslateSvcID);
    }

    internal ITranslatePlugin? GetReplacePlugin() => ResolvePlugin<ITranslatePlugin>(ReplaceService);

    internal ITranslatePlugin? GetImageTranslatePlugin() => ResolvePlugin<ITranslatePlugin>(ImageTranslateService);

    public override async Task<bool> DeleteAsync(Service service)
    {
        var result = await base.DeleteAsync(service);
        if (result && service == ReplaceService)
            DeactiveReplace();
        if (result && service == ImageTranslateService)
            DeactiveImTran();

        return result;
    }

    internal void ActiveImTran(Service svc)
    {
        if (svc.Supports<IDictionaryPlugin>())
        {
            AppMessageBox.Show(_i18n.GetTranslation("DictionaryServiceNotSupportReplace"), Constant.AppName, MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        ImageTranslateService = svc;

        _serviceSettings.ImageTranslateSvcID = ImageTranslateService?.ServiceID ?? string.Empty;
        _serviceSettings.Save();
    }

    internal void DeactiveImTran()
    {
        ImageTranslateService = null;
        _serviceSettings.ImageTranslateSvcID = string.Empty;
        _serviceSettings.Save();
    }

    internal void ActiveReplace(Service svc)
    {
        if (svc.Supports<IDictionaryPlugin>())
        {
            AppMessageBox.Show(_i18n.GetTranslation("DictionaryServiceNotSupportReplace"), Constant.AppName, MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        ReplaceService = svc;

        _serviceSettings.ReplaceSvcID = ReplaceService?.ServiceID ?? string.Empty;
        _serviceSettings.Save();
    }

    internal void DeactiveReplace()
    {
        ReplaceService = null;
        _serviceSettings.ReplaceSvcID = string.Empty;
        _serviceSettings.Save();
    }
}
