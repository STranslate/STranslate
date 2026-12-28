using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using STranslate.Core;
using STranslate.Plugin;

namespace STranslate.Services;

public partial class OcrService : BaseService
{
    private readonly ServiceSettings _serviceSettings;

    [ObservableProperty] public partial Service? ImageTranslateOcrService { get; set; }

    protected override ServiceType ServiceType => ServiceType.OCR;

    public OcrService(
        PluginManager pluginManager,
        ServiceManager serviceManager,
        PluginService PluginService,
        ServiceSettings serviceSettings,
        Internationalization i18n
    ) : base(pluginManager, serviceManager, PluginService, serviceSettings, i18n)
    {
        _serviceSettings = serviceSettings;

        LoadPlugins<IOcrPlugin>();
        LoadServices<IOcrPlugin>();
        InitialOtherService();
    }

    private void InitialOtherService()
        => ImageTranslateOcrService = Services.FirstOrDefault(s => s.ServiceID == _serviceSettings.ImageTranslateOcrSvcID);

    public override async Task<bool> DeleteAsync(Service service)
    {
        var result = await base.DeleteAsync(service);
        if (result && service == ImageTranslateOcrService)
        {
            ImageTranslateOcrService = null;
            _serviceSettings.ImageTranslateOcrSvcID = string.Empty;
            _serviceSettings.Save();
        }

        return result;
    }

    internal void ActiveImTranOcr(Service svc)
    {
        if (!SupportsBoxPoints(svc))
            return;

        ImageTranslateOcrService = svc;
        _serviceSettings.ImageTranslateOcrSvcID = svc.ServiceID;
        _serviceSettings.Save();
    }

    internal void DeactiveImTranOcr()
    {
        ImageTranslateOcrService = null;
        _serviceSettings.ImageTranslateOcrSvcID = string.Empty;
        _serviceSettings.Save();
    }

    internal Service? GetImageTranslateOcrServiceOrDefault()
    {
        // 专用服务可能是本地 OCR。失败时保留选择，避免把图片交给其他提供方。
        if (ImageTranslateOcrService is { } selected)
            return SupportsBoxPoints(selected) ? selected : null;

        return Services.FirstOrDefault(s => s.IsEnabled && SupportsBoxPoints(s));
    }

    internal IOcrPlugin? GetImageTranslateOcrSvcOrDefault()
        => GetImageTranslateOcrServiceOrDefault()?.InitializedPlugin as IOcrPlugin;

    internal static bool SupportsBoxPoints(Service? service)
    {
        if (service == null || ResolvePlugin<IOcrPlugin>(service) is not { } plugin)
            return false;

        try
        {
            return plugin.SupportBoxPoints();
        }
        catch (Exception ex)
        {
            service.Logger?.LogError(ex, "查询 OCR 服务 {ServiceId} 坐标能力失败", service.ServiceID);
            return false;
        }
    }

    internal (Service? Selected, List<Service> Candidates) GetImageTranslateOcrServices(bool queryCapabilities)
    {
        // 展开列表时每个引擎只查一次。选择和实际执行共用同一份能力查询结果。
        if (queryCapabilities)
        {
            var candidates = Services.Where(SupportsBoxPoints).ToList();
            var selected = ImageTranslateOcrService is { } preferred
                ? candidates.FirstOrDefault(s => s == preferred)
                : candidates.FirstOrDefault(s => s.IsEnabled);
            return (selected, candidates);
        }

        var current = GetImageTranslateOcrServiceOrDefault();
        return (current, Services.Where(s => s == current ||
            (s != ImageTranslateOcrService && s.InitializedPlugin != null && SupportsBoxPoints(s))).ToList());
    }
}
