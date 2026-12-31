using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using STranslate.Core;
using STranslate.Plugin;
using STranslate.ViewModels.Pages;

namespace STranslate.Tests;

public sealed class PluginMarketTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("STranslate-market-");

    private PluginMetaData Install(string id = "test")
    {
        var directory = _root.CreateSubdirectory(id).FullName;
        const string entry = "Test.dll";
        File.Copy(typeof(PluginMarketTests).Assembly.Location, Path.Combine(directory, entry));
        File.WriteAllText(Path.Combine(directory, Constant.PluginMetaFileName), JsonSerializer.Serialize(new
        {
            PluginID = id,
            Name = "Test",
            Version = "1.0.0",
            ExecuteFileName = entry
        }));
        return new PluginMetaData
        {
            PluginID = id,
            Name = "Test",
            Version = "1.0.0",
            ExecuteFileName = entry,
            PluginDirectory = directory
        };
    }

    private static string Stage(PluginMetaData plugin)
    {
        File.WriteAllText(Path.Combine(plugin.PluginDirectory, Constant.NeedDelete), "");
        var stage = Directory.CreateDirectory(plugin.PluginDirectory + Constant.NeedUpgrade).FullName;
        const string entry = "Test.dll";
        File.Copy(typeof(PluginMarketTests).Assembly.Location, Path.Combine(stage, entry));
        var manifest = new { plugin.PluginID, Version = "1.0.1", ExecuteFileName = entry };
        File.WriteAllText(Path.Combine(stage, Constant.PluginMetaFileName), JsonSerializer.Serialize(manifest));
        return stage;
    }

    private static PluginInstallResult? CheckImport(PluginMetaData installed, string version) =>
        PluginManager.GetUpgradeConflict(installed, version,
            key => key == "PluginUpgradeAlreadyStaged" ? "PluginUpgradeAlreadyStaged {0} {1}" : key);

    [Theory]
    [InlineData("1.0.1")]
    [InlineData("1.0.2")]
    public void ReimportDoesNotReportAnotherSuccessfulUpgrade(string version)
    {
        var installed = Install();
        Assert.Null(CheckImport(installed, "1.0.1"));
        var manifest = Path.Combine(Stage(installed), Constant.PluginMetaFileName);
        var original = File.ReadAllText(manifest);

        var result = CheckImport(installed, version);

        Assert.NotNull(result);
        Assert.False(result.Succeeded);
        Assert.False(result.RequiredUpgrade);
        Assert.Equal($"PluginUpgradeAlreadyStaged Test {version}", result.Message);
        Assert.Equal(original, File.ReadAllText(manifest));
    }

    [Fact]
    public void RefreshRestoresPendingRestartOnlyForTheStagedPlugin()
    {
        var installed = Install();
        var other = Install("other");
        var staged = Stage(installed);
        var refreshed = new PluginMarketInfo { PluginId = installed.PluginID, Version = "1.0.2" };
        var unaffected = new PluginMarketInfo { PluginId = other.PluginID, Version = "1.0.1" };

        PluginViewModel.UpdateInstallationStatus([refreshed, unaffected], [other, installed]);

        Assert.Equal(PluginActionStatus.PendingRestart, refreshed.ActionStatus);
        Assert.False(refreshed.CanUpgrade);
        Assert.Equal(PluginActionStatus.Upgrade, unaffected.ActionStatus);

        Directory.Delete(staged, recursive: true);
        File.Delete(Path.Combine(installed.PluginDirectory, Constant.NeedDelete));
        PluginViewModel.UpdateInstallationStatus([refreshed], [installed]);
        Assert.Equal(PluginActionStatus.Upgrade, refreshed.ActionStatus);
        Assert.Null(CheckImport(installed, "1.0.2"));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("no-marker")]
    [InlineData("no-manifest")]
    [InlineData("malformed")]
    [InlineData("different-id")]
    [InlineData("no-entry")]
    [InlineData("old-version")]
    [InlineData("invalid-version")]
    [InlineData("staged-for-deletion")]
    [InlineData("outside-entry")]
    public void IncompleteStageDoesNotReportPendingOrAllowOverwrite(string defect)
    {
        var plugin = Install();
        var stage = Stage(plugin);
        var manifest = Path.Combine(stage, Constant.PluginMetaFileName);
        var entry = new PluginMarketInfo { PluginId = plugin.PluginID, Version = "1.0.2" };
        PluginViewModel.UpdateInstallationStatus([entry], [plugin]);
        Assert.True(entry.IsPendingRestart);

        void WriteManifest(string id = "test", string version = "1.0.1", string file = "Test.dll") =>
            File.WriteAllText(manifest, JsonSerializer.Serialize(new { PluginID = id, Version = version, ExecuteFileName = file }));

        switch (defect)
        {
            case "empty":
                Directory.Delete(stage, recursive: true);
                Directory.CreateDirectory(stage);
                break;
            case "no-marker": File.Delete(Path.Combine(plugin.PluginDirectory, Constant.NeedDelete)); break;
            case "no-manifest": File.Delete(manifest); break;
            case "malformed": File.WriteAllText(manifest, "{"); break;
            case "different-id": WriteManifest(id: "other"); break;
            case "no-entry": File.Delete(Path.Combine(stage, "Test.dll")); break;
            case "old-version": WriteManifest(version: plugin.Version); break;
            case "invalid-version": WriteManifest(version: "invalid"); break;
            case "staged-for-deletion": File.WriteAllText(Path.Combine(stage, Constant.NeedDelete), ""); break;
            case "outside-entry":
                File.Copy(Path.Combine(stage, "Test.dll"), Path.Combine(_root.FullName, "Other.dll"));
                WriteManifest(file: Path.Combine("..", "Other.dll"));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }

        PluginViewModel.UpdateInstallationStatus([entry], [plugin]);

        Assert.False(entry.IsPendingRestart);
        Assert.False(entry.CanUpgrade);
        Assert.Equal(PluginActionStatus.InvalidUpgrade, entry.ActionStatus);
        var result = CheckImport(plugin, "1.0.2");
        Assert.NotNull(result);
        Assert.Equal(PluginInstallStatus.Failure, result.Status);
        Assert.Equal("PluginUpgradeStagingInvalid", result.Message);
        Assert.True(Directory.Exists(stage));
    }

    [Fact]
    public void RemovedPluginDoesNotKeepPendingRestartOnTheMarketEntry()
    {
        var entry = new PluginMarketInfo
        {
            PluginId = "removed", IsInstalled = true, UpgradeState = PluginUpgradeState.PendingRestart
        };
        PluginViewModel.UpdateInstallationStatus([entry], []);
        Assert.Equal(PluginActionStatus.Download, entry.ActionStatus);
    }

    [Fact]
    public void UninstallMarksAStagedUpgradeForDeletion()
    {
        var plugin = Install();
        var staged = Stage(plugin);
        using var manager = new PluginManager(NullLogger<PluginManager>.Instance);

        Assert.True(manager.UninstallPlugin(plugin));
        Assert.True(File.Exists(Path.Combine(plugin.PluginDirectory, Constant.NeedDelete)));
        Assert.True(File.Exists(Path.Combine(staged, Constant.NeedDelete)));
    }

    [Theory]
    [InlineData("no-marker")]
    [InlineData("malformed")]
    public void InvalidStagedUpgradeDoesNotDeleteTheOriginalPluginOnStartup(string defect)
    {
        var plugin = Install();
        var staged = Stage(plugin);
        var manifest = Path.Combine(staged, Constant.PluginMetaFileName);
        if (defect == "no-marker")
            File.Delete(Path.Combine(plugin.PluginDirectory, Constant.NeedDelete));
        else
            File.WriteAllText(manifest, "{");

        using var manager = new PluginManager(NullLogger<PluginManager>.Instance);
        var loaded = manager.GetAllPluginMetaData([_root.FullName]);

        Assert.Single(loaded);
        Assert.Equal(plugin.PluginID, loaded[0].PluginID);
        Assert.True(Directory.Exists(plugin.PluginDirectory));
        Assert.True(Directory.Exists(staged));
    }

    [Fact]
    public void ValidStagedUpgradeIsPromotedOnStartup()
    {
        var plugin = Install();
        var staged = Stage(plugin);
        using var manager = new PluginManager(NullLogger<PluginManager>.Instance);

        var loaded = manager.GetAllPluginMetaData([_root.FullName]);

        Assert.Single(loaded);
        Assert.Equal("1.0.1", loaded[0].Version);
        Assert.False(Directory.Exists(staged));
        Assert.True(Directory.Exists(plugin.PluginDirectory));
    }

    [Fact]
    public void UninstallRemovesBothOriginalAndStagedDirectoriesOnStartup()
    {
        var plugin = Install();
        var staged = Stage(plugin);
        using var manager = new PluginManager(NullLogger<PluginManager>.Instance);
        manager.UninstallPlugin(plugin);

        var loaded = manager.GetAllPluginMetaData([_root.FullName]);

        Assert.Empty(loaded);
        Assert.False(Directory.Exists(plugin.PluginDirectory));
        Assert.False(Directory.Exists(staged));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
