using STranslate.Core;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace STranslate.Tests;

public class BundledLanguageTests
{
    private static readonly XName Key = XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");

    [Fact]
    public void AppAndPluginTranslationsPreserveEnglishKeysAndPlaceholders()
    {
        var app = Path.Combine(AppContext.BaseDirectory, "Languages");
        var files = new DirectoryInfo(app).GetFiles("*.xaml").Select(file => file.Name).ToArray();
        foreach (var language in AvailableLanguages.GetAvailableLanguages())
            Assert.Contains(language.LanguageCode + ".xaml", files);

        var plugins = Directory.GetDirectories(Path.Combine(AppContext.BaseDirectory, "Plugins"), "STranslate.Plugin.*");
        Assert.NotEmpty(plugins);
        var translations = files.Where(name => name != "en.xaml").ToArray();
        foreach (var directory in plugins.Select(plugin => Path.Combine(plugin, "Languages")).Prepend(app))
        {
            var english = ReadStrings(Path.Combine(directory, "en.xaml"));
            Assert.All(translations.Select(file => Path.Combine(directory, file)), path =>
            {
                // 没有独立界面文案的插件可以省略空词典。
                if (english.Count == 0 && !File.Exists(path))
                    return;

                var translated = ReadStrings(path);
                Assert.Empty(english.Keys.Except(translated.Keys));
                Assert.Empty(translated.Keys.Except(english.Keys));
                foreach (var (key, value) in translated)
                {
                    Assert.False(string.IsNullOrWhiteSpace(value), $"{key} 译文为空");
                    Assert.True(Placeholders(english[key]).SequenceEqual(Placeholders(value)),
                        $"{key} 与英文占位符不一致");
                }
            });
        }
    }

    private static Dictionary<string, string> ReadStrings(string path) =>
        XElement.Load(path).Elements().ToDictionary(
            element => element.Attribute(Key)!.Value, element => element.Value, StringComparer.Ordinal);

    // 译文可以调整占位符顺序，须保留各个格式参数、模板变量和替换引用的出现次数。
    private static IEnumerable<string> Placeholders(string value) =>
        Regex.Matches(value, @"\$?\{[^{}]+\}|\$[A-Za-z0-9_]+")
            .Select(match => match.Value).Order(StringComparer.Ordinal);
}
