using STranslate.Controls;
using STranslate.Core;
using STranslate.Views;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    private static async Task VerifyHeaderActionsAsync(MainWindow main, Settings settings)
    {
        var header = Descendants((DependencyObject)main.Content).OfType<HeaderControl>().Single();
        var actions = Descendants(header).OfType<ItemsControl>().Single(c => c.ItemsSource == header.VisibleActions);
        var initial = settings.MainHeaderVisibleActions.ToArray();

        // 只统计可配置区域的 IconButton。固定的置顶、设置、关闭按钮和弹层内的服务项单独处理。
        async Task CheckAsync(string step, IReadOnlyList<string> expected)
        {
            await Idle();
            main.UpdateLayout();
            var buttons = Descendants(actions).OfType<IconButton>().Count();
            var popups = Descendants(header).OfType<ServiceSwitcherPopup>().Count();
            Console.WriteLine($"header-{step} items={actions.Items.Count} buttons={buttons} popups={popups}");
            if (!actions.Items.Cast<string>().SequenceEqual(expected) || popups != 1 ||
                buttons != expected.Count + (expected.Contains(MainHeaderActions.HistoryNavigation) ? 1 : 0))
                throw new InvalidDataException();

            foreach (var action in expected)
            {
                var group = Buttons(action);
                if (action == MainHeaderActions.HistoryNavigation)
                {
                    if (group.Length != 2 || group[0].Command != header.HistoryPreviousCommand ||
                        group[1].Command != header.HistoryNextCommand) throw new InvalidDataException();
                }
                else if (group.Length != 1 || group[0].Visibility != Visibility.Visible)
                    throw new InvalidDataException();
            }
        }

        IconButton[] Buttons(string action) =>
            Descendants(actions.ItemContainerGenerator.ContainerFromItem(action)).OfType<IconButton>().ToArray();

        await CheckAsync("prewarm", initial);
        var popup = Descendants(header).OfType<ServiceSwitcherPopup>().Single();
        main.Show();
        await Idle();

        async Task OpenAsync()
        {
            var button = Buttons(MainHeaderActions.ServiceSwitcher).Single();
            var toggle = Descendants(button).OfType<ToggleButton>().Single();
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            await Idle();
            if (!header.IsServiceSwitcherOpen || !popup.IsOpen || popup.DataContext != header ||
                popup.PlacementTarget != actions.ItemContainerGenerator.ContainerFromItem(MainHeaderActions.ServiceSwitcher))
                throw new InvalidDataException();
        }

        await OpenAsync();
        var services = Descendants(popup.Child).OfType<ItemsControl>().Single(c => c.ItemsSource == header.QuickServiceItems);
        var first = header.QuickServiceItems!.First().Service;
        var option = Descendants(services.ItemContainerGenerator.ContainerFromIndex(0)).OfType<Button>().Single();
        if (services.Items.Count != 49 || option.Command != header.ToggleQuickServiceCommand ||
            option.CommandParameter != first || !option.IsEnabled) throw new InvalidDataException();
        var enabled = first.IsEnabled;
        option.Command.Execute(option.CommandParameter);
        if (first.IsEnabled == enabled) throw new InvalidDataException();
        option.Command.Execute(option.CommandParameter);
        if (first.IsEnabled != enabled) throw new InvalidDataException();

        // 移除正在使用的操作，重新排序并恢复，弹层应复用且不能再引用原容器。
        settings.ApplyMainHeaderVisibleActions([MainHeaderActions.Ocr]);
        await CheckAsync("removed", [MainHeaderActions.Ocr]);
        if (popup.IsOpen || header.IsServiceSwitcherOpen || popup.PlacementTarget != null) throw new InvalidDataException();
        var reversed = initial.Reverse().ToArray();
        settings.ApplyMainHeaderVisibleActions(reversed);
        await CheckAsync("reordered", reversed);
        await OpenAsync();
        popup.SetCurrentValue(Popup.IsOpenProperty, false);
        await Idle();
        if (header.IsServiceSwitcherOpen || Buttons(MainHeaderActions.ServiceSwitcher).Single().IsOn)
            throw new InvalidDataException();
        settings.ApplyMainHeaderVisibleActions(MainHeaderActions.All);
        await CheckAsync("all", MainHeaderActions.All);
        settings.ApplyMainHeaderVisibleActions(initial);
        await CheckAsync("restored", initial);
        if (Descendants(header).OfType<ServiceSwitcherPopup>().Single() != popup) throw new InvalidDataException();
        main.Hide();
        Console.WriteLine("工具栏排序、服务开关、历史命令和弹层复用检查通过。");
    }
}
