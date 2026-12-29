using iNKORE.UI.WPF.Modern.Controls;
using STranslate.Views;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 仅读取已加载的程序集，不能通过解析 SDK 类型来检查它是否已加载。
    private static void CheckAssemblies(string stage, bool expectS3)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        var names = assemblies.Select(assembly => assembly.GetName().Name).ToHashSet();
        var s3 = names.Contains("AWSSDK.S3");
        var core = names.Contains("AWSSDK.Core");
        Console.WriteLine($"{stage} assemblies={assemblies.Length} AWSSDK.S3={s3} AWSSDK.Core={core}");
        if (s3 != expectS3 || core != expectS3) throw new InvalidDataException();
    }

    private static async Task VerifyPagesAsync(bool scan)
    {
        var previous = new Dictionary<string, FrameworkElement>();
        for (var round = 1; round <= 2; round++)
        {
            var window = new SettingsWindow();
            window.Show();
            await Idle();
            var menu = (NavigationView)window.FindName("RootNavigation");
            var items = menu.MenuItems.OfType<NavigationViewItem>()
                .SelectMany(item => item.MenuItems.OfType<NavigationViewItem>().Prepend(item))
                .Where(item => item.Tag is string).ToArray();
            var current = new Dictionary<string, FrameworkElement>();
            foreach (var item in items)
            {
                var tag = (string)item.Tag;
                menu.SelectedItem = item;
                await Idle();
                var page = CurrentPage(window);
                if (page is not { IsLoaded: true } || page.GetType().Name != tag || Window.GetWindow(page) != window)
                    throw new InvalidDataException();
                previous.TryGetValue(tag, out var old);
                if (page == old || tag != "PromptLibraryPage" &&
                    (page.DataContext?.GetType().Name != tag[..^4] + "ViewModel" || page.DataContext == old?.DataContext))
                    throw new InvalidDataException();
                current.Add(tag, page);
            }
            if (current.Count < 12) throw new InvalidDataException();
            // 同一窗口返回已访问的页面，应从同一作用域得到原实例。
            foreach (var item in items)
            {
                menu.SelectedItem = item;
                await Idle();
                if (CurrentPage(window) != current[(string)item.Tag]) throw new InvalidDataException();
            }
            window.Close();
            await Idle();
            previous = current;
            CheckAssemblies($"window{round} pages={current.Count}", scan);
        }
        var files = CheckLocalBackup();
        CheckAssemblies($"local files={files}", scan);
        // 从首次进入 SDK 前计时，包含类型加载、客户端构造和离线列表查询。
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        await CheckS3BackupAsync();
        var elapsed = Stopwatch.GetElapsedTime(start);
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        Console.WriteLine(FormattableString.Invariant($"firstS3 ms={elapsed.TotalMilliseconds:F2} allocated={bytes}"));
        CheckAssemblies("s3", true);
    }
}
