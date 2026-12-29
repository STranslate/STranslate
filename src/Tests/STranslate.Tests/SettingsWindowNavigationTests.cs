using MemoryBaseline;
using Microsoft.Extensions.DependencyInjection;
using STranslate.Plugin;
using STranslate.ViewModels.Pages;
using STranslate.Views;
using System.Reflection;
using System.Windows.Controls;

namespace STranslate.Tests;

/// <summary>
/// 验证设置窗口把服务选中状态应用到当前导航页面的 ViewModel。
/// </summary>
[Collection("WPF UI")]
public class SettingsWindowNavigationTests
{
    [Theory]
    [InlineData("COcr", "COcrPeers", false)]
    [InlineData("C", "CPeers", true)]
    public void SettingsProbeKeepsIdenticalNavigationOrderWithAndWithoutAutomation(
        string standard, string withPeers, bool allServices)
    {
        string[] expected = allServices
            ? ["Ocr.OpenAI", "Ocr.Baidu", "Translate.OpenAI", "Translate.BigModel", "Translate.DeepL"]
            : ["Ocr.OpenAI"];
        Assert.Equal(expected, SettingsLifetime.Services(standard));
        Assert.Equal(expected, SettingsLifetime.Services(withPeers));
        Assert.False(SettingsLifetime.WalksPeers(standard));
        Assert.True(SettingsLifetime.WalksPeers(withPeers));
    }

    [Fact]
    public void BuiltInOcrSharesSettingsButCreatesAnIndependentViewForEachHost()
    {
        WpfUiCollection.Run(() =>
        {
            var context = DispatchProxy.Create<IPluginContext, OpenAIModelDiscoveryTests.ServiceProxy>();
            ((OpenAIModelDiscoveryTests.ServiceProxy)(object)context).Handler = (method, _) =>
                method.Name == nameof(IPluginContext.LoadSettingStorage) ? new Plugin.Ocr.OcrSpace.Settings() : null;
            using var plugin = new Plugin.Ocr.OcrSpace.Main();
            plugin.Init(context);
            var first = plugin.GetSettingUI();
            var second = plugin.GetSettingUI();
            Assert.NotSame(first, second);
            Assert.NotNull(first.DataContext);
            Assert.Same(first.DataContext, second.DataContext);
        });
    }

    [Fact]
    public void DisposingPageScopeReleasesSelectionWithoutDestroyingLegacyView()
    {
        WpfUiCollection.Run(() =>
        {
            using var root = new ServiceCollection().AddScoped(_ => new OcrViewModel(null!)).BuildServiceProvider();
            var service = new Service { Plugin = new SettingsPlugin() };
            var cached = service.Plugin.GetSettingUI();
            OcrViewModel page;
            using (var scope = root.CreateScope())
            {
                page = scope.ServiceProvider.GetRequiredService<OcrViewModel>();
                page.SelectedItem = service;
                Assert.Same(cached, page.SettingUI);
            }
            Assert.Null(page.SelectedItem);
            Assert.Null(page.SettingUI);
            using var reopened = root.CreateScope();
            var next = reopened.ServiceProvider.GetRequiredService<OcrViewModel>();
            next.SelectedItem = service;
            Assert.Same(cached, next.SettingUI);
        });
    }

    [Fact]
    public void SelectingAnotherOcrPluginReplacesTheSettingsControlOnTheSamePage()
    {
        WpfUiCollection.Run(() =>
        {
            // 只走选中项的变更逻辑，不初始化全局 OCR 服务或发起识别请求。
            var vm = new OcrViewModel(null!);
            var first = new Service { ServiceID = "a", MetaData = new() { PluginID = "ocr-a" }, Plugin = new SettingsPlugin() };
            var second = new Service { ServiceID = "b", MetaData = new() { PluginID = "ocr-b" }, Plugin = new SettingsPlugin() };
            foreach (var selected in new[] { first, second, first })
            {
                SettingsWindow.ApplySelectedService(vm, selected);
                Assert.Same(selected, vm.SelectedItem);
                Assert.Same(selected.Plugin.GetSettingUI(), vm.SettingUI);
            }
        });
    }

    private sealed class SettingsPlugin : IOcrPlugin
    {
        private readonly UserControl _control = new();
        public Control GetSettingUI() => _control;
        public IEnumerable<LangEnum> SupportedLanguages => [];
        public void Init(IPluginContext context) => throw new NotSupportedException();
        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }

    /// <summary>
    /// 验证导航携带的服务会成为页面的当前选中项。
    /// </summary>
    [Fact]
    public void ApplySelectedServiceSetsSelectionOnNavigatedPageViewModel()
    {
        var service = new Service();
        var viewModel = new TestServiceSelectionViewModel();

        SettingsWindow.ApplySelectedService(viewModel, service);

        Assert.Same(service, viewModel.SelectedItem);
    }

    /// <summary>
    /// 验证普通导航不会清除页面已有的服务选中状态。
    /// </summary>
    [Fact]
    public void ApplySelectedServiceDoesNotClearExistingSelectionWhenNoServiceWasProvided()
    {
        var service = new Service();
        var viewModel = new TestServiceSelectionViewModel { SelectedItem = service };

        SettingsWindow.ApplySelectedService(viewModel, null);

        Assert.Same(service, viewModel.SelectedItem);
    }

    /// <summary>
    /// 验证受保护操作执行期间会进入导航状态，并在结束后恢复原状态。
    /// </summary>
    [Fact]
    public void RunWithNavigationProtectionSetsAndRestoresNavigationState()
    {
        var navigation = new TestNavigation();

        SettingsWindow.RunWithNavigationProtection(
            navigation,
            () => Assert.True(navigation.IsNavigated));

        Assert.False(navigation.IsNavigated);
    }

    /// <summary>
    /// 验证导航保护支持嵌套调用，并保留调用前已经存在的导航状态。
    /// </summary>
    [Fact]
    public void RunWithNavigationProtectionPreservesExistingStateWhenNested()
    {
        var navigation = new TestNavigation { IsNavigated = true };

        SettingsWindow.RunWithNavigationProtection(
            navigation,
            () => SettingsWindow.RunWithNavigationProtection(
                navigation,
                () => Assert.True(navigation.IsNavigated)));

        Assert.True(navigation.IsNavigated);
    }

    /// <summary>
    /// 验证受保护操作抛出异常时仍会恢复导航状态。
    /// </summary>
    [Fact]
    public void RunWithNavigationProtectionRestoresStateWhenActionThrows()
    {
        var navigation = new TestNavigation();

        Assert.Throws<InvalidOperationException>(() =>
            SettingsWindow.RunWithNavigationProtection(
                navigation,
                () => throw new InvalidOperationException("test")));

        Assert.False(navigation.IsNavigated);
    }

    private sealed class TestServiceSelectionViewModel : IServiceSelectionViewModel
    {
        public Service? SelectedItem { get; set; }
    }

    private sealed class TestNavigation : INavigation
    {
        public bool IsNavigated { get; set; }
    }
}
