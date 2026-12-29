using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace STranslate.Tests;

[Collection("WPF UI")]
public class LanguageResourcesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("STranslate_Languages_");

    public void Dispose() => _root.Delete(true);

    // 通过 WPF 元素初始化 XAML 加载环境，确保单独运行时也能读取文件词典。
    private static ResourceDictionary CreateResources() => new FrameworkElement().Resources;

    [Fact]
    public void CompleteTranslationKeepsOnePluginEntryAndRefreshesDynamicResource()
    {
        WpfUiCollection.Run(() =>
        {
            var app = Write("App", "en", ("AppLabel", "On disk"));
            Write("App", "zh-cn", ("AppLabel", "应用"));
            var plugin = Write("Plugin", "en", ("PluginLabel", "English"));
            Write("Plugin", "zh-cn", ("PluginLabel", "简体中文"));
            var label = new TextBlock();
            var resources = label.Resources;
            resources.MergedDictionaries.Add(new ResourceDictionary { ["AppLabel"] = "Embedded" });
            var languages = new LanguageResources(resources, NullLogger.Instance);
            languages.Initialize(app, [plugin], "zh-cn");
            label.SetResourceReference(TextBlock.TextProperty, "PluginLabel");

            Assert.Equal("简体中文", label.Text);
            Assert.Equal("应用", resources["AppLabel"]);
            Assert.Equal(1, CountDefinitions(resources, "PluginLabel"));

            languages.ChangeLanguage("en");
            Assert.Equal("English", label.Text);
            Assert.Equal("Embedded", resources["AppLabel"]);
            Assert.Equal(1, CountDefinitions(resources, "AppLabel"));
            Assert.Equal(1, CountDefinitions(resources, "PluginLabel"));

            languages.ChangeLanguage("zh-cn");
            Assert.Equal("简体中文", label.Text);
            Assert.Equal(1, CountDefinitions(resources, "PluginLabel"));
        });
    }

    [Fact]
    public void EqualKeyCountsStillFallBackByExactKeyAndRemovePreviousTranslations()
    {
        WpfUiCollection.Run(() =>
        {
            var app = Write("App", "en", ("AppLabel", "App"));
            var plugin = Write("Plugin", "en", ("Title", "Title"), ("Help", "Help"));
            Write("Plugin", "zh-cn", ("Title", "标题"), ("help", "帮助"));
            var resources = CreateResources();
            var languages = new LanguageResources(resources, NullLogger.Instance);
            languages.Initialize(app, [plugin], "zh-cn");

            Assert.Equal("标题", resources["Title"]);
            Assert.Equal("Help", resources["Help"]);
            Assert.Equal("帮助", resources["help"]);
            Assert.Equal(1, CountDefinitions(resources, "Title"));
            Assert.False(resources.Contains("Unknown"));

            languages.ChangeLanguage("ja");
            Assert.Equal("Title", resources["Title"]);
            Assert.Equal("Help", resources["Help"]);
            Assert.False(resources.Contains("help"));
            Assert.Equal(1, CountDefinitions(resources, "Title"));
        });
    }

    [Fact]
    public void MissingKeysUseEnglishBelowCurrentLanguageButMissingFilesKeepPluginOrder()
    {
        WpfUiCollection.Run(() =>
        {
            var app = Write("App", "zh-cn", ("AppWins", "应用"), ("PluginWins", "应用"));
            var first = Write("First", "en", ("Shared", "First"), ("Missing", "First"));
            Write("First", "zh-cn", ("Shared", "第一"), ("PluginWins", "第一"), ("WholeFile", "第一"));
            var second = Write("Second", "en", ("Shared", "Second"), ("Missing", "Second"), ("AppWins", "Second"));
            Write("Second", "zh-cn", ("PluginWins", "第二"));
            var third = Write("Third", "en", ("WholeFile", "Third"));
            var resources = CreateResources();
            var languages = new LanguageResources(resources, NullLogger.Instance);
            languages.Initialize(app, [first, second, third], "zh-cn");

            Assert.Equal("应用", resources["AppWins"]);
            Assert.Equal("第一", resources["Shared"]);
            Assert.Equal("第二", resources["PluginWins"]);
            Assert.Equal("Second", resources["Missing"]);
            Assert.Equal("Third", resources["WholeFile"]);
        });
    }

    [Fact]
    public void InstalledPluginUsesCurrentLanguageAndFallbackAcrossSwitches()
    {
        WpfUiCollection.Run(() =>
        {
            var app = Write("App", "zh-cn", ("AppLabel", "应用"));
            var original = Write("Original", "en", ("Title", "Original"));
            var resources = CreateResources();
            var languages = new LanguageResources(resources, NullLogger.Instance);
            languages.Initialize(app, [original], "en");
            Assert.Equal("Original", resources["Title"]);
            languages.ChangeLanguage("zh-cn");

            var installed = Write("Installed", "en", ("Title", "Title"), ("Help", "Help"), ("AppLabel", "Plugin"));
            Write("Installed", "zh-cn", ("Title", "标题"));
            languages.AddPlugin(installed);
            languages.AddPlugin(installed);
            Assert.Equal("标题", resources["Title"]);
            Assert.Equal("Help", resources["Help"]);
            Assert.Equal(1, CountDefinitions(resources, "Help"));
            Assert.Equal("应用", resources["AppLabel"]);

            languages.ChangeLanguage("en");
            Assert.Equal("Title", resources["Title"]);
            Assert.Equal("Plugin", resources["AppLabel"]);
            var another = Write("Another", "en", ("NewLabel", "New"));
            Write("Another", "zh-cn", ("NewLabel", "新增"));
            languages.AddPlugin(another);
            Assert.Equal("New", resources["NewLabel"]);

            languages.ChangeLanguage("zh-cn");
            Assert.Equal("新增", resources["NewLabel"]);
            Assert.Equal("标题", resources["Title"]);
            Assert.Equal("Help", resources["Help"]);
            Assert.Equal(1, CountDefinitions(resources, "NewLabel"));
        });
    }

    [Fact]
    public void ComplexDictionaryPreservesEnglishLayerAndStaticResourceReferences()
    {
        WpfUiCollection.Run(() =>
        {
            var app = Write("App", "zh-cn", ("AppLabel", "应用"));
            var plugin = Write("Plugin", "en", ("Title", "Title"), ("Help", "Help"));
            WriteXaml("Plugin", "zh-cn", """
                <sys:String x:Key="Title">标题</sys:String>
                <SolidColorBrush x:Key="Accent" Color="Red" />
                <Border x:Key="Sample" Background="{StaticResource Accent}" />
                """);
            var resources = CreateResources();
            var languages = new LanguageResources(resources, NullLogger.Instance);
            languages.Initialize(app, [plugin], "zh-cn");

            Assert.Equal("标题", resources["Title"]);
            Assert.Equal("Help", resources["Help"]);
            Assert.Equal(2, CountDefinitions(resources, "Title"));
            Assert.Same(resources["Accent"], Assert.IsType<Border>(resources["Sample"]).Background);

            languages.ChangeLanguage("en");
            Assert.False(resources.Contains("Sample"));
            Assert.Equal(1, CountDefinitions(resources, "Title"));
        });
    }

    private static int CountDefinitions(ResourceDictionary resources, string key) =>
        resources.Keys.Cast<object>().Count(k => Equals(k, key)) +
        resources.MergedDictionaries.Sum(child => CountDefinitions(child, key));

    private string Write(string owner, string language, params (string Key, string Value)[] entries)
    {
        var strings = entries.Select(e => $"""<sys:String x:Key="{e.Key}">{e.Value}</sys:String>""");
        return WriteXaml(owner, language, string.Join(Environment.NewLine, strings));
    }

    private string WriteXaml(string owner, string language, string contents)
    {
        var directory = _root.CreateSubdirectory(Path.Combine(owner, "Languages")).FullName;
        File.WriteAllText(Path.Combine(directory, language + ".xaml"), $"""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                xmlns:sys="clr-namespace:System;assembly=mscorlib">
                {contents}
            </ResourceDictionary>
            """);
        return directory;
    }
}
