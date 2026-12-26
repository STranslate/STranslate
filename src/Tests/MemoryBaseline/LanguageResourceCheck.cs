using STranslate.Core;
using System.IO;
using System.Windows;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    // 与场景 A 分开运行。这里会额外读取文件并触发资源实例化，不能计入冷启动。
    private static void VerifyLanguageResources()
    {
        var folders = DataLocation.PluginDirectories.Where(Directory.Exists)
            .SelectMany(root => Directory.GetDirectories(root))
            .Select(plugin => Path.Combine(plugin, "Languages"))
            .Where(Directory.Exists).ToArray();
        var english = new Dictionary<string, string>();
        foreach (var folder in folders)
            ReadStrings(Path.Combine(folder, "en.xaml"), english);
        if (english.Count == 0) throw new InvalidDataException("未找到插件英文键");

        var language = Get<Internationalization>();
        Check("启动");
        foreach (var code in new[] { "zh-cn", "en", "zh-tw", "ja", "ko", "tr", "ru", "uk", "zh-cn" })
        {
            language.ChangeLanguage(code);
            Check(code);
        }

        void Check(string code)
        {
            var plugins = Application.Current.Resources.MergedDictionaries
                .Where(dictionary => dictionary.Source is { IsFile: true } source &&
                    folders.Contains(Path.GetDirectoryName(source.LocalPath), StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (plugins.Length == 0) throw new InvalidDataException("未找到已加载的插件词典");
            var definitions = plugins.Sum(dictionary => dictionary.Keys.OfType<string>().Count(english.ContainsKey));
            var checkedKeys = 0;
            if (code != "启动")
            {
                // 用原版优先级独立重建参照，包含与主程序同名的插件键。
                var expected = new Dictionary<string, string>(english);
                if (code != "en")
                {
                    ReadStrings(Path.Combine(Constant.ProgramDirectory, "Languages", code + ".xaml"), expected);
                    foreach (var folder in folders)
                    {
                        var file = Path.Combine(folder, code + ".xaml");
                        ReadStrings(File.Exists(file) ? file : Path.Combine(folder, "en.xaml"), expected);
                    }
                }
                foreach (var key in english.Keys)
                {
                    if (Application.Current.TryFindResource(key) as string != expected[key])
                        throw new InvalidDataException($"插件翻译与参照不一致，语言 {code}，序号 {checkedKeys}");
                    checkedKeys++;
                }
            }
            Console.WriteLine($"{code} 插件词典 {plugins.Length}，英文键 {english.Count}，词典中同名定义 {definitions}，核对值 {checkedKeys}");
        }

        static void ReadStrings(string path, Dictionary<string, string> values)
        {
            if (!File.Exists(path)) return;
            var dictionary = new ResourceDictionary { Source = new Uri(path) };
            foreach (var key in dictionary.Keys.OfType<string>())
                if (dictionary[key] is string value)
                    values[key] = value;
        }
    }
}
