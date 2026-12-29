using STranslate.Core;
using STranslate.Plugin;

namespace STranslate.Services;

public partial class TtsService : BaseService
{
    protected override ServiceType ServiceType => ServiceType.TTS;

    public TtsService(
        PluginManager pluginManager,
        ServiceManager serviceManager,
        PluginService PluginService,
        ServiceSettings serviceSettings,
        Internationalization i18n
    ) : base(pluginManager, serviceManager, PluginService, serviceSettings, i18n)
    {
        LoadPlugins<ITtsPlugin>();
        LoadServices<ITtsPlugin>();
    }

    // 只有调用方主动停止朗读时才返回 false。插件超时等异常仍由调用方处理。
    internal static async Task<bool> TryPlayAsync(ITtsPlugin plugin, string text, CancellationToken cancellationToken)
    {
        try
        {
            await plugin.PlayAudioAsync(text, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
