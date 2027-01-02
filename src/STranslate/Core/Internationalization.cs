using Microsoft.Extensions.Logging;
using STranslate.Plugin;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Xml;

namespace STranslate.Core;

public class Internationalization(ILogger<Internationalization> logger, PluginManager pluginManager)
{
    private const string Folder = "Languages";
    private const string DefaultLanguageCode = "en";
    private const string MetaExtension = ".json";
    private LanguageResources? _languageResources;
    private LanguageResources Resources => _languageResources ??= new(Application.Current.Resources, logger);
    public event Action? OnLanguageChanged;
    private I18nPair _lastLanguagePair = AvailableLanguages.English;

    private string SystemLanguageCode { get; set; } = null!;

    #region Initialization

    /// <summary>
    /// Initialize language. Will change app language and plugin language based on settings.
    /// </summary>
    public void InitializeLanguage(string languageCode)
    {
        InitSystemLanguageCode();
        if (languageCode != Constant.SystemLanguageCode)
        {
            ChangeCultureInfo(languageCode);
        }
        // Get actual language
        if (languageCode == Constant.SystemLanguageCode)
        {
            languageCode = SystemLanguageCode;
        }

        // Get language by language code and change language
        var language = GetLanguageByLanguageCode(languageCode);

        Resources.Initialize(Path.Combine(Constant.ProgramDirectory, Folder), PluginLanguageDirectories(), language.LanguageCode);
        ApplyLanguage(language);
    }

    /// <summary>
    /// Initialize the system language code based on the current culture.
    /// </summary>
    private void InitSystemLanguageCode()
    {
        var availableLanguages = AvailableLanguages.GetAvailableLanguages();

        // Retrieve the language identifiers for the current culture.
        // ChangeLanguage method overrides the CultureInfo.CurrentCulture, so this needs to
        // be called at startup in order to get the correct lang code of system. 
        var currentCulture = CultureInfo.CurrentCulture;
        var twoLetterCode = currentCulture.TwoLetterISOLanguageName;
        var threeLetterCode = currentCulture.ThreeLetterISOLanguageName;
        var fullName = currentCulture.Name;

        // Try to find a match in the available languages list
        foreach (var language in availableLanguages)
        {
            var languageCode = language.LanguageCode;

            if (string.Equals(languageCode, twoLetterCode, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(languageCode, threeLetterCode, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(languageCode, fullName, StringComparison.OrdinalIgnoreCase))
            {
                SystemLanguageCode = languageCode;
            }
        }

        // Default to English if no match is found
        if (string.IsNullOrEmpty(SystemLanguageCode))
            SystemLanguageCode = DefaultLanguageCode;
    }

    private static IEnumerable<string> PluginLanguageDirectories()
    {
        foreach (var pluginsDir in DataLocation.PluginDirectories)
        {
            if (!Directory.Exists(pluginsDir)) continue;

            foreach (var dir in Directory.EnumerateDirectories(pluginsDir))
            {
                var pluginLanguageDir = Path.Combine(dir, Folder);
                if (Directory.Exists(pluginLanguageDir))
                    yield return pluginLanguageDir;
            }
        }
    }

    public void LoadInstalledPluginLanguages(string pluginDirectory)
    {
        Resources.AddPlugin(Path.Combine(pluginDirectory, Folder));

        // 更新插件元数据语言
        var jsonPath = Path.Combine(pluginDirectory, Folder, $"{_lastLanguagePair.LanguageCode}{MetaExtension}");

        if (!File.Exists(jsonPath))
            return;

        var plugin = pluginManager.AllPluginMetaDatas
            .FirstOrDefault(p => p.PluginDirectory == pluginDirectory);
        if (plugin == null)
            return;
        try
        {
            var jsonContent = File.ReadAllText(jsonPath);
            var meta = JsonSerializer.Deserialize<PluginMetaData>(jsonContent)
                ?? throw new InvalidOperationException($"Failed to deserialize {jsonPath}");
            plugin.Name = string.IsNullOrWhiteSpace(meta.Name) ? plugin.Name : meta.Name;
            plugin.Description = string.IsNullOrWhiteSpace(meta.Description) ? plugin.Description : meta.Description;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"Failed to update metadata for <{plugin.Name}> from {jsonPath}");
        }
    }

    #endregion

    #region Change Language

    /// <summary>
    /// Change language during runtime. Will change app language and plugin language & save settings.
    /// </summary>
    /// <param name="languageCode"></param>
    public void ChangeLanguage(string languageCode)
    {
        languageCode = languageCode.NonNull();

        // Get actual language if language code is system
        if (languageCode == Constant.SystemLanguageCode)
        {
            languageCode = SystemLanguageCode;
        }

        // Get language by language code and change language
        var language = GetLanguageByLanguageCode(languageCode);

        // Change language
        Resources.ChangeLanguage(language.LanguageCode);
        ApplyLanguage(language);
    }

    private I18nPair GetLanguageByLanguageCode(string languageCode)
    {
        var language = AvailableLanguages.GetAvailableLanguages().
            FirstOrDefault(o => o.LanguageCode.Equals(languageCode, StringComparison.OrdinalIgnoreCase));
        if (language == null)
        {
            logger.LogError($"Language code can't be found <{languageCode}>");
            _lastLanguagePair = AvailableLanguages.English;
            return AvailableLanguages.English;
        }
        else
        {
            _lastLanguagePair = language;
            return language;
        }
    }

    private void ApplyLanguage(I18nPair language)
    {
        // Change culture info
        ChangeCultureInfo(language.LanguageCode);

        // Raise event for plugins after culture is set
        UpdatePluginMetadataTranslations(language.LanguageCode);

        OnLanguageChanged?.Invoke();
    }

    private void ChangeCultureInfo(string languageCode)
    {
        // Culture of main thread
        // Use CreateSpecificCulture to preserve possible user-override settings in Windows, if Flow's language culture is the same as Windows's
        CultureInfo currentCulture;
        try
        {
            currentCulture = CultureInfo.CreateSpecificCulture(languageCode);
        }
        catch (CultureNotFoundException)
        {
            currentCulture = CultureInfo.CreateSpecificCulture(SystemLanguageCode);
        }
        CultureInfo.CurrentCulture = currentCulture;
        CultureInfo.CurrentUICulture = currentCulture;
        var thread = Thread.CurrentThread;
        thread.CurrentCulture = currentCulture;
        thread.CurrentUICulture = currentCulture;
    }

    #endregion

    #region Available Languages

    public List<I18nPair> LoadAvailableLanguages()
    {
        var list = AvailableLanguages.GetAvailableLanguages();
        list.Insert(0, new I18nPair(Constant.SystemLanguageCode, AvailableLanguages.GetSystemTranslation(SystemLanguageCode)));
        return list;
    }

    #endregion

    #region Get Translations

    public string GetTranslation(string key)
    {
        var translation = Application.Current?.TryFindResource(key);
        return translation as string ?? MissingTranslation(key);
    }

    internal string MissingTranslation(string key)
    {
        var message = $"No Translation for key {key}";
        logger.LogError("No Translation for key {Key}", key);
        return message;
    }

    #endregion

    #region Update Metadata

    public void UpdatePluginMetadataTranslations(string languageCode)
    {
        foreach (var plugin in pluginManager.AllPluginMetaDatas)
        {
            var jsonPath = Path.Combine(plugin.PluginDirectory, Folder, $"{languageCode}{MetaExtension}");

            if (!File.Exists(jsonPath))
                continue;

            try
            {
                var jsonContent = File.ReadAllText(jsonPath);
                var meta = JsonSerializer.Deserialize<PluginMetaData>(jsonContent)
                    ?? throw new InvalidOperationException($"Failed to deserialize {jsonPath}");
                plugin.Name = string.IsNullOrWhiteSpace(meta.Name) ? plugin.Name : meta.Name;
                plugin.Description = string.IsNullOrWhiteSpace(meta.Description) ? plugin.Description : meta.Description;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, $"Failed to update metadata for <{plugin.Name}> from {jsonPath}");
            }
        }
    }


    #endregion
}

internal sealed class LanguageResources(ResourceDictionary resources, ILogger logger)
{
    private readonly List<string> _pluginDirectories = [];
    private readonly List<ResourceDictionary> _loaded = [];
    private ResourceDictionary? _firstCurrent;
    private string? _appDirectory;
    private string _languageCode = "en";

    internal void Initialize(string appLanguageDirectory, IEnumerable<string> pluginLanguageDirectories, string languageCode)
    {
        _appDirectory = appLanguageDirectory;
        _pluginDirectories.Clear();
        _pluginDirectories.AddRange(pluginLanguageDirectories.Distinct(StringComparer.OrdinalIgnoreCase));
        ChangeLanguage(languageCode);
    }

    internal void ChangeLanguage(string languageCode)
    {
        foreach (var dictionary in _loaded)
            resources.MergedDictionaries.Remove(dictionary);

        _loaded.Clear();
        _firstCurrent = null;
        _languageCode = languageCode;
        Load(_appDirectory, _pluginDirectories);
    }

    internal void AddPlugin(string pluginLanguageDirectory)
    {
        if (!Directory.Exists(pluginLanguageDirectory) ||
            _pluginDirectories.Contains(pluginLanguageDirectory, StringComparer.OrdinalIgnoreCase))
            return;

        Load(null, [pluginLanguageDirectory]);
        _pluginDirectories.Add(pluginLanguageDirectory);
    }

    private void Load(string? appDirectory, IEnumerable<string> pluginDirectories)
    {
        // 主程序英文已内嵌在 App.xaml，设置搜索还需要直接枚举顶层的主程序语言字典。
        var appFile = appDirectory == null || _languageCode == "en" ? null : FindFile(appDirectory, _languageCode);
        var plugins = pluginDirectories.Select(directory => (
            Current: _languageCode == "en" ? null : FindFile(directory, _languageCode),
            English: FindFile(directory, "en"))).ToArray();

        if (_languageCode != "en")
        {
            // 缺键回退的优先级低于所有当前语言，热安装时也要插在当前语言层之前。
            var fallbacks = GetFallbacks(appFile, plugins);
            if (fallbacks != null)
            {
                foreach (var dictionary in fallbacks)
                    AddFallback(dictionary);
            }
            else
            {
                // 复杂 XAML 可跨目录引用 StaticResource，沿用先装全部英文、再装当前语言的顺序。
                foreach (var plugin in plugins)
                    if (plugin.English != null)
                        AddFallback(ReadDictionary(plugin.English));
            }
        }

        if (appFile != null)
            AddCurrent(appFile);

        foreach (var plugin in plugins)
        {
            // 缺整份文件时，英文仍按该插件在当前语言层的位置参与覆盖。
            if ((plugin.Current ?? plugin.English) is { } path)
                AddCurrent(path);
        }
    }

    private string? FindFile(string directory, string language)
    {
        var path = Path.Combine(directory, language + ".xaml");
        if (File.Exists(path))
            return path;

        logger.LogDebug("未找到语言文件 {Path}", path);
        return null;
    }

    private static ResourceDictionary ReadDictionary(string path) => new() { Source = new Uri(path, UriKind.Absolute) };

    private void AddFallback(ResourceDictionary dictionary)
    {
        var dictionaries = resources.MergedDictionaries;
        dictionaries.Insert(_firstCurrent == null ? dictionaries.Count : dictionaries.IndexOf(_firstCurrent), dictionary);
        _loaded.Add(dictionary);
    }

    private void AddCurrent(string path)
    {
        var dictionary = ReadDictionary(path);
        resources.MergedDictionaries.Add(dictionary);
        _firstCurrent ??= dictionary;
        _loaded.Add(dictionary);
    }

    private static List<ResourceDictionary>? GetFallbacks(string? appFile, (string? Current, string? English)[] plugins)
    {
        if (appFile != null && !TryReadStringKeys(appFile, null))
            return null;

        List<ResourceDictionary> fallbacks = [];
        HashSet<string> current = new(StringComparer.Ordinal);
        HashSet<string> english = new(StringComparer.Ordinal);
        foreach (var (currentFile, englishFile) in plugins)
        {
            current.Clear();
            english.Clear();
            if (currentFile != null && !TryReadStringKeys(currentFile, current))
                return null;
            if (englishFile == null)
                continue;
            if (!TryReadStringKeys(englishFile, english))
                return null;
            if (currentFile == null || english.IsSubsetOf(current))
                continue;

            // 仅缺键时交给 WPF 解析英文，保留 XAML 空白、转义等语义，再去掉已翻译的键。
            var fallback = ReadDictionary(englishFile);
            foreach (var key in current)
                fallback.Remove(key);
            fallbacks.Add(fallback);
        }

        return fallbacks;
    }

    private static bool TryReadStringKeys(string path, HashSet<string>? keys)
    {
        const string xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        using var file = File.OpenRead(path);
        using var reader = XmlReader.Create(file);
        if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "ResourceDictionary" ||
            reader.GetAttribute("Source") != null)
            return false;

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
                continue;
            if (reader.Depth != 1 || reader.LocalName != "String" ||
                reader.NamespaceURI != "clr-namespace:System;assembly=mscorlib" ||
                reader.GetAttribute("Key", xaml) is not { } key || key.StartsWith('{'))
                return false;

            keys?.Add(key);
        }
        return true;
    }
}

internal static class AvailableLanguages
{
    public static I18nPair English = new("en", "English");
    public static I18nPair Chinese = new("zh-cn", "中文");
    public static I18nPair Chinese_TW = new("zh-tw", "中文（繁体）");
    public static I18nPair Japanese = new("ja", "日本語");
    public static I18nPair Korean = new("ko", "한국어");
    public static I18nPair Turkish = new("tr", "Türkçe");
    public static I18nPair Russian = new("ru", "Русский");
    public static I18nPair Ukrainian = new("uk", "Українська");
    public static I18nPair Portuguese_BR = new("pt-br", "Português (Brasil)");

    public static List<I18nPair> GetAvailableLanguages()
    {
        List<I18nPair> languages =
        [
            English,
            Chinese,
            Chinese_TW,
            Japanese,
            Korean,
            Turkish,
            Russian,
            Ukrainian,
            Portuguese_BR,
        ];
        return languages;
    }

    public static string GetSystemTranslation(string languageCode)
    {
        return languageCode switch
        {
            "en" => "System",
            "tr" => "Sistem",
            "zh-cn" => "系统",
            "zh-tw" => "系統",
            "ja" => "システム",
            "ko" => "시스템",
            "ru" => "Система",
            "uk" => "Система",
            "pt-br" => "Sistema",
            _ => "System",
        };
    }
}
