using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using STranslate.ViewModels.Pages;
using STranslate.Views.Pages;
using System.Collections.ObjectModel;

namespace STranslate.Core;

public static class Extensions
{
    public static T NonNull<T>(this T? value) =>
        value is null ? throw new NullReferenceException($"Value of type {typeof(T)} is null.") : value;

    public static ObservableCollection<T> ToObservableCollection<T>(this IEnumerable<T> source)
    {
        return source is ObservableCollection<T> observableCollection ? observableCollection : new ObservableCollection<T>(source);
    }

    public static string GetIntValue(this Enum value) => Convert.ToInt32(value).ToString();

    internal static IServiceCollection AddSettingsPages(this IServiceCollection services)
    {
        // 与 SettingsWindow.Navigate 同步维护，避免启动时扫描整个程序集并提前加载 S3 SDK。
        services.TryAddScoped<GeneralPage>();
        services.TryAddScoped<GeneralViewModel>();
        services.TryAddScoped<TranslatePage>();
        services.TryAddScoped<TranslateViewModel>();
        services.TryAddScoped<OcrPage>();
        services.TryAddScoped<OcrViewModel>();
        services.TryAddScoped<TtsPage>();
        services.TryAddScoped<TtsViewModel>();
        services.TryAddScoped<VocabularyPage>();
        services.TryAddScoped<VocabularyViewModel>();
        services.TryAddScoped<StandalonePage>();
        services.TryAddScoped<StandaloneViewModel>();
        services.TryAddScoped<PromptLibraryPage>();
        services.TryAddScoped<HistoryPage>();
        services.TryAddScoped<HistoryViewModel>();
        services.TryAddScoped<PluginPage>();
        services.TryAddScoped<PluginViewModel>();
        services.TryAddScoped<HotkeyPage>();
        services.TryAddScoped<HotkeyViewModel>();
        services.TryAddScoped<NetworkPage>();
        services.TryAddScoped<NetworkViewModel>();
        services.TryAddScoped<AboutPage>();
        services.TryAddScoped<AboutViewModel>();

        // 保留原命名空间扫描注册的插件市场数据类型。
        services.TryAddScoped<PluginMarketInfo>();
        services.TryAddScoped<PluginInfo>();
        services.TryAddScoped<PluginLanguageInfo>();

        return services;
    }
}
