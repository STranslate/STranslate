using STranslate.Controls;
using STranslate.Converters;
using STranslate.Plugin;
using STranslate.ViewModels.Pages;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class LazyUiTests
{
    [Fact]
    public void TemplatesAndPromptBindingWaitForServiceActivation()
    {
        WpfUiCollection.Run(() =>
        {
            var attempts = 0;
            using var service = new Service
            {
                IsEnabled = false,
                MetaData = new() { PluginType = typeof(LegacyLlm) },
                RuntimeFactory = _ =>
                {
                    attempts++;
                    return (new LegacyLlm(), null!);
                }
            };
            var resources = (ResourceDictionary)Application.LoadComponent(
                new Uri("/STranslate;component/Controls/OutputControl.xaml", UriKind.Relative));
            var output = (OutputPluginSelector)resources["OutputPluginSelector"];
            var prompts = (OutputComboBoxSelector)resources["OutputComboBoxSelector"];
            var panel = new ServicePanelItemSelector { TranslateTemplate = new DataTemplate() };
            var container = new ContentPresenter();
            Assert.Same(output.TranslateTemplate, output.SelectTemplate(service, container));
            Assert.Same(panel.TranslateTemplate, panel.SelectTemplate(service, container));
            var template = prompts.SelectTemplate(service, container);
            Assert.Same(prompts.ComboBoxTemplate, template);

            var box = Assert.IsType<PromptComboBox>(template!.LoadContent());
            var changes = 0;
            box.PromptChanged += (_, _) => changes++;
            box.DataContext = service;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Empty(box.Items);
            Assert.Equal(0, attempts);

            Assert.True(service.TryInitialize());
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(1, attempts);
            Assert.Equal(0, box.SelectedIndex);
            Assert.Equal(0, changes);
            box.SelectedIndex = 1;
            Assert.Equal(1, changes);
        });
    }

    [Fact]
    public void SettingsKeepSelectionAndAllowRetryAfterInitializationFailure()
    {
        WpfUiCollection.Run(() =>
        {
            var attempts = 0;
            using var service = new Service
            {
                MetaData = new() { PluginType = typeof(LegacyLlm) },
                RuntimeFactory = _ => ++attempts == 1
                    ? throw new InvalidOperationException()
                    : (new LegacyLlm(), null!)
            };
            using var page = new TranslateViewModel(null!) { SelectedItem = service };
            Assert.Same(service, page.SelectedItem);
            Assert.True(service.InitializationFailed);
            var retry = Assert.IsType<Button>(page.SettingUI);
            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(service.InitializationFailed);
            Assert.IsType<UserControl>(page.SettingUI);
            Assert.Equal(2, attempts);
        });
    }

    [Fact]
    public void ClosedMenuDoesNotQueryOcrCapability()
    {
        WpfUiCollection.Run(() =>
        {
            var attempts = 0;
            using var service = new Service
            {
                MetaData = new() { PluginType = typeof(IOcrPlugin) },
                RuntimeFactory = _ =>
                {
                    attempts++;
                    throw new InvalidOperationException();
                }
            };
            var converter = new ImTranOcrEligibilityConverter();
            object GetVisibility(bool open) => converter.Convert([ApplicationCommands.Open, service, open],
                typeof(Visibility), null!, CultureInfo.InvariantCulture);
            Assert.Equal(Visibility.Collapsed, GetVisibility(false));
            Assert.Equal(0, attempts);
            Assert.Equal(Visibility.Collapsed, GetVisibility(true));
            Assert.Equal(1, attempts);
        });
    }

    private sealed class LegacyLlm : LlmTranslatePluginBase
    {
        public LegacyLlm() => Prompts = [new("一", [], true), new("二", [])];
        public override Control GetSettingUI() => new UserControl();
        public override string? GetSourceLanguage(LangEnum langEnum) => null;
        public override string? GetTargetLanguage(LangEnum langEnum) => null;
        public override void Init(IPluginContext context) { }
        public override void Dispose() { }
        public override Task TranslateAsync(TranslateRequest request, TranslateResult result,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
