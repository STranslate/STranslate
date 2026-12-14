using STranslate.Converters;
using STranslate.Core;
using STranslate.Services;
using STranslate.Views;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    private static void VerifyIcons(MainWindow main)
    {
        var paths = Get<ServiceManager>().AllServices.Select(s => s.IconPath).ToArray();
        if (paths.Length != 49 || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 37)
            throw new InvalidDataException();

        var converter = new ImagePathToSourceConverter();
        BitmapSource Read(string path, int pixels) =>
            converter.Convert(path, typeof(ImageSource), pixels, CultureInfo.InvariantCulture) as BitmapSource
            ?? throw new InvalidDataException();

        // 以固定服务顺序循环请求，保留全部引用直到计数完成，避免将 GC 回收误判为命中。
        var images = Enumerable.Range(0, 156).Select(i => Read(paths[i % paths.Length], 32)).ToArray();
        var distinct = images.Distinct<BitmapSource>(ReferenceEqualityComparer.Instance).ToArray();
        var bytes = distinct.Sum(image => 4L * image.PixelWidth * image.PixelHeight);
        Console.WriteLine($"icons paths=37 requests={images.Length} instances={distinct.Length} decodedBytes={bytes}");
        if (distinct.Length != 37 || distinct.Any(i => !i.IsFrozen || i.PixelWidth > 32 || i.PixelHeight > 32))
            throw new InvalidDataException();
        for (var i = 0; i < images.Length; i++)
            if (images[i] != Read(paths[i % paths.Length], 32)) throw new InvalidDataException();

        var icons = Descendants((DependencyObject)main.Content).OfType<Image>()
            .Where(image => image.GetType().Name == "PluginIcon").ToArray();
        if (icons.Length == 0 || icons.Any(icon => icon.Source is not BitmapSource { IsFrozen: true }))
            throw new InvalidDataException();

        var service = Get<TranslateService>().Services.First(s => s.IconPath == s.MetaData.IconPath);
        var original = Read(service.IconPath, 32);
        var directory = Directory.CreateTempSubdirectory("icon-reset-");
        var copy = Path.Combine(directory.FullName, Path.GetFileName(service.IconPath));
        File.Copy(service.IconPath, copy);
        service.IconPath = copy;
        var custom = Read(copy, 32);
        Get<TranslateService>().ResetIcon(service);
        if (File.Exists(copy) || service.IconPath != service.MetaData.IconPath ||
            original == Read(service.IconPath, 32)) throw new InvalidDataException();
        GC.KeepAlive(custom);

        // 仅对隔离目录中的插件副本走升级暂存流程，不替换用户安装的插件。
        var plugins = Get<PluginManager>();
        var plugin = plugins.AllPluginMetaDatas.First(p => !p.IsPrePlugin);
        var root = Path.GetFullPath(Path.GetTempPath());
        if (!Path.GetFullPath(plugin.PluginDirectory).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var before = Read(plugin.IconPath, 32);
        var staging = Directory.CreateDirectory(Path.Combine(root, Constant.TmpPluginFolderName, "icon-check"));
        File.Copy(plugin.IconPath, Path.Combine(staging.FullName, "icon.png"));
        if (!plugins.UpgradePlugin(plugin, "icon-check.spkg") || before == Read(plugin.IconPath, 32))
            throw new InvalidDataException();
        Console.WriteLine($"icons prewarm={icons.Length} reset=ok upgrade=ok");
    }
}
