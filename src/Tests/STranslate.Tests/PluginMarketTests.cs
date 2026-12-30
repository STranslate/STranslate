using STranslate.Core;
using STranslate.Plugin;
using STranslate.ViewModels.Pages;

namespace STranslate.Tests;

public class PluginMarketTests
{
    [Fact]
    public void RefreshRestoresPendingRestartOnlyForTheStagedPlugin()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var installed = new PluginMetaData
            {
                PluginID = "staged", Version = "1.0.0",
                PluginDirectory = root.CreateSubdirectory("plugin").FullName
            };
            var other = new PluginMetaData
            {
                PluginID = "other", Version = "1.0.0",
                PluginDirectory = root.CreateSubdirectory("other").FullName
            };
            var staged = Directory.CreateDirectory(installed.PluginDirectory + Constant.NeedUpgrade);
            var refreshed = new PluginMarketInfo { PluginId = installed.PluginID, Version = "1.0.1" };
            var unaffected = new PluginMarketInfo { PluginId = other.PluginID, Version = "1.0.1" };

            PluginViewModel.UpdateInstallationStatus([refreshed, unaffected], [other, installed]);

            Assert.Equal(PluginActionStatus.PendingRestart, refreshed.ActionStatus);
            Assert.False(refreshed.CanUpgrade);
            Assert.Equal(PluginActionStatus.Upgrade, unaffected.ActionStatus);

            staged.Delete();
            PluginViewModel.UpdateInstallationStatus([refreshed], [installed]);
            Assert.Equal(PluginActionStatus.Upgrade, refreshed.ActionStatus);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemovedPluginDoesNotKeepPendingRestartOnTheMarketEntry()
    {
        var entry = new PluginMarketInfo { PluginId = "removed", IsInstalled = true, IsPendingRestart = true };
        PluginViewModel.UpdateInstallationStatus([entry], []);
        Assert.Equal(PluginActionStatus.Download, entry.ActionStatus);
    }
}
