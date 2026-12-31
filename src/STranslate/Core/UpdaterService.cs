using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Extensions.Logging;
using STranslate.Controls;
using STranslate.Helpers;
using STranslate.Plugin;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using STranslate.Views;
using STranslate.Views.Pages;
using Velopack;
using Velopack.Sources;

namespace STranslate.Core;

/// <summary>
/// 提供手动更新与后台更新检查能力。
/// </summary>
public class UpdaterService(
    ILogger<UpdaterService> logger,
    Internationalization i18n,
    INotification notification
    )
{
    private static readonly HttpClient RedirectProbeClient = CreateRedirectProbeClient();
    private SemaphoreSlim UpdateLock { get; } = new SemaphoreSlim(1);

    /// <summary>
    /// 手动检查并执行更新流程。
    /// </summary>
    public async Task UpdateAppAsync()
    {
        using var activity = App.BeginActivity();
        await UpdateLock.WaitAsync();
        try
        {
            notification.Show(i18n.GetTranslation("UpdateCheck"), i18n.GetTranslation("CheckingForUpdates"));

            var updateManager = CreateUpdateManager();

            var newUpdateInfo = await updateManager.CheckForUpdatesAsync();

            if (newUpdateInfo == null)
            {
                AppMessageBox.Show(i18n.GetTranslation("NoUpdateInfoFound"), Constant.AppName);
                logger.LogInformation("No update info found.");
                return;
            }

            var newReleaseVersion = SemanticVersioning.Version.Parse(newUpdateInfo.TargetFullRelease.Version.ToString());
            var currentVersion = SemanticVersioning.Version.Parse(Constant.Version);

            logger.LogInformation($"Future Release <{JsonSerializer.Serialize(newUpdateInfo.TargetFullRelease)}>");

            if (newReleaseVersion <= currentVersion)
            {
                AppMessageBox.Show(i18n.GetTranslation("AlreadyLatestVersion"), Constant.AppName);
                logger.LogInformation("You are already on the latest version.");
                return;
            }

            var dialogResult = await new UpdateChangelogDialog(newReleaseVersion.ToString()).ShowAsync();
            if (dialogResult != ContentDialogResult.Primary)
            {
                logger.LogInformation("User cancelled the update.");
                return;
            }

            logger.LogInformation($"New version {newReleaseVersion} found. Downloading...");

            await updateManager.DownloadUpdatesAsync(newUpdateInfo);

            if (DataLocation.PortableDataLocationInUse())
            {
                FilesFolders.CopyAll(DataLocation.PortableDataPath, DataLocation.TmpConfigDirectory, AppMessageBox.Show);

                if (!FilesFolders.VerifyBothFolderFilesEqual(DataLocation.PortableDataPath, DataLocation.TmpConfigDirectory, AppMessageBox.Show))
                    AppMessageBox.Show(string.Format(i18n.GetTranslation("PortableDataMoveError"),
                        DataLocation.PortableDataPath,
                        DataLocation.TmpConfigDirectory), Constant.AppName);
            }

            var newVersionTips = NewVersionTips(newReleaseVersion.ToString());

            notification.Show(i18n.GetTranslation("UpdateReady"), newVersionTips);
            logger.LogInformation($"Update success:{newVersionTips}");

            if (AppMessageBox.Show(newVersionTips, Constant.AppName, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                updateManager.WaitExitThenApplyUpdates(newUpdateInfo);
                App.RequestShutdown(AppShutdownReason.ApplicationUpdate);
            }
        }
        catch (Exception e)
        {
            HandleManualUpdateFailure(e);
        }
        finally
        {
            UpdateLock.Release();
        }
    }

    /// <summary>
    /// 后台检查更新；发现新版本时发送带按钮通知，并引导到设置-关于页。
    /// </summary>
    /// <returns>是否触发了“发现新版本”通知。</returns>
    public async Task<bool> NotifyUpdateIfAvailableAsync()
    {
        using var activity = App.BeginActivity();
        await UpdateLock.WaitAsync();
        try
        {
            var updateManager = CreateUpdateManager();
            var newUpdateInfo = await updateManager.CheckForUpdatesAsync();

            if (newUpdateInfo == null)
            {
                logger.LogDebug("No update info found during background check.");
                return false;
            }

            var newReleaseVersion = SemanticVersioning.Version.Parse(newUpdateInfo.TargetFullRelease.Version.ToString());
            var currentVersion = SemanticVersioning.Version.Parse(Constant.Version);
            logger.LogInformation($"Future Release <{JsonSerializer.Serialize(newUpdateInfo.TargetFullRelease)}>");

            if (newReleaseVersion <= currentVersion)
            {
                logger.LogDebug("You are already on the latest version during background check.");
                return false;
            }

            var releaseVersion = newReleaseVersion.ToString();

            notification.ShowWithButton(
                i18n.GetTranslation("UpdateCheck"),
                i18n.GetTranslation("UpdateOpenAboutButton"),
                OpenUpdateSettingsPage,
                string.Format(i18n.GetTranslation("UpdateAvailableTrayMessage"), releaseVersion));

            logger.LogInformation("Found new version {Version} and notified user by tray toast.", releaseVersion);
            return true;
        }
        catch (Exception e)
        {
            if (FallbackUpdateSource.IsRateLimitException(e))
            {
                logger.LogWarning(e, "Background update check hit GitHub API rate limit and fallback release feed failed.");
            }
            else if (FallbackUpdateSource.IsNetworkException(e))
            {
                logger.LogWarning(e, "Background update check failed due to network/proxy issue.");
            }
            else
            {
                logger.LogError(e, "Background update check error occurred.");
            }

            return false;
        }
        finally
        {
            UpdateLock.Release();
        }
    }

    private static HttpClient CreateRedirectProbeClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        if (!client.DefaultRequestHeaders.UserAgent.TryParseAdd($"{Constant.AppName}/{Constant.Version}"))
            client.DefaultRequestHeaders.UserAgent.TryParseAdd(Constant.AppName);
        return client;
    }

    private UpdateManager CreateUpdateManager() =>
        new(CreateUpdateSource(logger));

    internal static IUpdateSource CreateUpdateSource(ILogger logger) =>
        new FallbackUpdateSource(
            new GithubSource(
                Constant.Github,
                accessToken: default,
                prerelease: false,
                downloader: new GithubApiFileDownloader()),
            async () =>
            {
                var downloadUrl = await FallbackUpdateSource.ResolvePinnedLatestReleaseDownloadUrlAsync(
                    RedirectProbeClient,
                    Constant.GithubLatestRelease,
                    Constant.GithubLatestReleaseDownload,
                    logger);
                return new SimpleWebSource(downloadUrl);
            },
            ex => logger.LogWarning(
                ex,
                "GitHub Releases API returned HTTP 403/429; falling back to GitHub latest release download feed."));

    internal void HandleManualUpdateFailure(Exception e) =>
        HandleManualUpdateFailure(e, i18n.GetTranslation);

    internal void HandleManualUpdateFailure(Exception e, Func<string, string> translate)
    {
        if (FallbackUpdateSource.IsRateLimitException(e))
        {
            logger.LogError(e, "GitHub API rate limit exceeded and fallback release feed failed.");
            notification.ShowWithButton(
                translate("UpdateFailed"),
                translate("UpdateOpenReleasesButton"),
                OpenReleasesPage,
                translate("UpdateRateLimitedMessage"));
            return;
        }

        if (FallbackUpdateSource.IsNetworkException(e))
            logger.LogError(e, "Check your connection and proxy settings to GitHub.");
        else
            logger.LogError(e, "Error Occurred");

        notification.Show(translate("UpdateFailed"), translate("UpdateFailedMessage"));
    }

    private void OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Constant.GithubReleases,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to open GitHub Releases page from update notification.");
        }
    }

    private string NewVersionTips(string version) =>
        string.Format(i18n.GetTranslation("NewVersionTips"), version);

    private void OpenUpdateSettingsPage()
    {
        Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await SingletonWindowOpener.OpenAsync<SettingsWindow>();
                Application.Current.Windows
                    .OfType<SettingsWindow>()
                    .FirstOrDefault()
                    ?.Navigate(nameof(AboutPage), false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to navigate to Settings-About from update notification.");
            }
        }));
    }
}
