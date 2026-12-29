using STranslate.Core;
using STranslate.Plugin;
using STranslate.Plugin.ModelSelection;
using STranslate.ViewModels;
using STranslate.ViewModels.Pages;
using STranslate.Views;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 仅修改隔离快照。使用固定占位值，不调用模型目录或翻译接口，不输出任何配置值。
    private static async Task VerifySettingsUiAsync()
    {
        // 使用临时实例覆盖快照中尚未配置服务的内置插件，不改变用于测量的服务集合。
        var builtIns = Get<PluginManager>().AllPluginMetaDatas.Where(p => p.IsPrePlugin).ToArray();
        foreach (var metadata in builtIns)
        {
            using var context = new PluginContext(metadata, Guid.NewGuid().ToString("N"));
            using var plugin = metadata.CreatePluginService();
            plugin.Init(context);
            var first = plugin.GetSettingUI();
            var second = plugin.GetSettingUI();
            if (first == second || first.DataContext == null || first.DataContext != second.DataContext)
                throw new InvalidDataException();
        }
        Console.WriteLine($"已验证 {builtIns.Length} 个内置插件共用配置且独立创建设置控件。");

        var services = Get<ServiceManager>().AllServices;
        var ocr = services.First(s => s.MetaData is { IsPrePlugin: true, AssemblyName: "STranslate.Plugin.Ocr.OpenAI" });
        var translation = services.First(s => s.MetaData is { IsPrePlugin: true, AssemblyName: "STranslate.Plugin.Translate.OpenAI" });
        var legacy = services.First(s => s.MetaData is
            { IsPrePlugin: false, AssemblyName: "STranslate.Plugin.Translate.GoogleWebsite", Version: "1.0.0" });
        Control? oldView = null;
        for (var round = 0; round < 2; round++)
        {
            var window = new SettingsWindow();
            window.Show();
            await Idle();
            await CheckSettingsPageAsync(window, "OcrPage", ocr);
            var ocrPage = (OcrViewModel)CurrentPage(window).DataContext;
            await CheckEditorAsync(window, ocrPage.SettingUI!, ocr, round == 0);
            await CheckSettingsPageAsync(window, "TranslatePage", translation);
            var translatePage = (TranslateViewModel)CurrentPage(window).DataContext;
            await CheckEditorAsync(window, translatePage.SettingUI!, translation, round == 0);

            // 关于页可在设置窗口仍打开时启动向导，同一服务必须能在两个宿主中独立显示。
            var wizard = new WelcomeSetupWindow();
            var vm = (WelcomeSetupViewModel)wizard.DataContext;
            vm.SelectedTranslateService = translation;
            vm.SelectedOcrService = ocr;
            vm.SelectedStepIndex = 1;
            wizard.Show();
            await Idle();
            if (vm.TranslateSettingUI == translatePage.SettingUI || vm.OcrSettingUI == ocrPage.SettingUI)
                throw new InvalidDataException();
            await CheckEditorAsync(wizard, vm.TranslateSettingUI!, translation, false);
            vm.SelectedStepIndex = 2;
            await Idle();
            await CheckEditorAsync(wizard, vm.OcrSettingUI!, ocr, false);
            wizard.Close();
            await Idle();
            if (vm.SelectedTranslateService != null || vm.SelectedOcrService != null ||
                vm.TranslateSettingUI != null || vm.OcrSettingUI != null || wizard.Content != null)
                throw new InvalidDataException();

            await CheckSettingsPageAsync(window, "TranslatePage", legacy);
            var view = translatePage.SettingUI!;
            if (oldView != null && view != oldView) throw new InvalidDataException();
            oldView = view;
            SettingsLifetime.WalkAutomationTree(window, view);
            window.Close();
            await Idle();
            if (ocrPage.SelectedItem != null || ocrPage.SettingUI != null ||
                translatePage.SelectedItem != null || translatePage.SettingUI != null || window.Content != null)
                throw new InvalidDataException();
            Console.WriteLine($"第 {round + 1} 轮设置页、欢迎向导、旧插件重开及自动化树检查通过。");
        }
    }

    private static async Task CheckEditorAsync(Window window, Control control, Service service, bool edit)
    {
        const string secret = "isolated-test-input";
        const string model = "isolated-test-model";
        SettingsLifetime.WalkAutomationTree(window, control);
        var password = Descendants(control).OfType<PasswordBox>().Single(b => PasswordBoxAssistant.GetAttach(b));
        var combo = Descendants(control).OfType<ComboBox>().Single(c => c.Name == "ModelBox" && c.DataContext is ModelPicker);
        var picker = (ModelPicker)combo.DataContext;
        if (edit)
        {
            password.Password = secret;
            password.GetBindingExpression(PasswordBoxAssistant.PasswordProperty)!.UpdateSource();
            picker.CommitModel(model);
            picker.CommitModel("isolated-test-alternative");
            await Idle();
            combo.SetCurrentValue(Selector.SelectedValueProperty, model);
            await Idle();
        }

        var file = Path.Combine(service.MetaData.PluginSettingsDirectoryPath, $"{service.ServiceID}.json");
        using var saved = JsonDocument.Parse(File.ReadAllText(file));
        if (password.Password != secret || picker.Model != model || combo.SelectedValue as string != model ||
            saved.RootElement.GetProperty("ApiKey").GetString() != secret || saved.RootElement.GetProperty("Model").GetString() != model)
            throw new InvalidDataException();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }
}
