using STranslate.Controls;
using STranslate.Plugin;
using STranslate.ViewModels;
using STranslate.Views;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 同时检查真实容器、模板和服务顺序。仅把模板设为 Collapsed 仍然会生成容器。
    private static async Task VerifyServiceViewsAsync(MainWindow main)
    {
        var vm = Get<MainWindowViewModel>();
        var services = vm.TranslateService.Services;
        var root = (DependencyObject)main.Content;
        var rows = Descendants(root).OfType<OutputControl>().Single();
        var pins = Descendants(root).OfType<ItemsControl>().Single(c => c.GetType() == typeof(ItemsControl) &&
            c.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.ParentBinding.Path.Path is "PinnedServices" or "TranslateService.Services");

        static FrameworkElement Container(ItemsControl list, Service item) =>
            list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement ?? throw new InvalidDataException();

        async Task CheckAsync(string step)
        {
            await Idle();
            if (!main.IsVisible) PrepareHiddenLayout(main);
            main.UpdateLayout();
            await Idle();
            var enabled = services.Where(s => s.IsEnabled).ToArray();
            static bool Pinned(Service s) => s.Options is { ExecMode: ExecutionMode.Pinned, TemporaryDisplay: false };
            var rowCount = rows.Items.Cast<Service>().Count(s => Descendants(Container(rows, s)).OfType<Expander>().Any());
            var pinCount = pins.Items.Cast<Service>().Count(s => Descendants(Container(pins, s)).OfType<Button>().Any());
            Console.WriteLine($"{step} enabled={enabled.Length} rows={rows.Items.Count}/{rowCount} pins={pins.Items.Count}/{pinCount}");
            if (services.Count != 35 || rowCount + pinCount != enabled.Length ||
                !rows.Items.Cast<Service>().SequenceEqual(enabled.Where(s => !Pinned(s))) ||
                !pins.Items.Cast<Service>().SequenceEqual(enabled.Where(Pinned)))
                throw new InvalidDataException();
        }

        await CheckAsync("prewarm");
        var item = services.First(s => s.IsEnabled && s.Plugin is ITranslatePlugin);
        var other = services.First(s => s.IsEnabled && s != item);
        var original = Container(rows, other);
        vm.ToggleQuickServiceCommand.Execute(item);
        await CheckAsync("disabled");
        vm.ToggleQuickServiceCommand.Execute(item);
        await CheckAsync("enabled");
        main.Show();
        await Idle();
        services.Move(services.IndexOf(item), services.Count - 1);
        await CheckAsync("reordered");

        // 使用隔离实例的本地翻译替身，实际经过主窗口的手动翻译、回译和临时展开命令。
        var plugin = (ITranslatePlugin)item.Plugin;
        item.Options!.ExecMode = ExecutionMode.Manual;
        item.Options.AutoBackTranslation = false;
        vm.InputText = BaselineSamples.Input;
        await vm.SingleTranslateCommand.ExecuteAsync(item);
        await CheckAsync("manual");
        if (!plugin.TransResult.IsSuccess || plugin.TransResult.Text.Length == 0) throw new InvalidDataException();
        await vm.SingleTransBackCommand.ExecuteAsync(item);
        await CheckAsync("back");
        if (!plugin.TransBackResult.IsSuccess || plugin.TransBackResult.Text.Length == 0) throw new InvalidDataException();

        item.Options.ExecMode = ExecutionMode.Pinned;
        await CheckAsync("pinned");
        var button = Descendants(Container(pins, item)).OfType<Button>().Single();
        if (button.Command != vm.TemporaryTranslateCommand || button.CommandParameter != item) throw new InvalidDataException();
        vm.InputText = "temporary";
        var previous = plugin.TransResult.Text;
        button.Command.Execute(button.CommandParameter);
        await (vm.SingleTranslateCommand.ExecutionTask ?? throw new InvalidDataException());
        await CheckAsync("temporary");
        if (!item.Options.TemporaryDisplay || !plugin.TransResult.IsSuccess || plugin.TransResult.Text == previous)
            throw new InvalidDataException();

        vm.InputText = BaselineSamples.Input;
        await vm.TranslateCommand.ExecuteAsync(null);
        await CheckAsync("reset");
        if (item.Options.TemporaryDisplay || Container(rows, other) != original) throw new InvalidDataException();
        main.Hide();
        Console.WriteLine("服务分组、排序、手动翻译、回译、钉住、临时展开和未变行复用检查通过。");
    }
}
