using System.IO;

namespace STranslate.Services;

internal static class RemoteBackupDownload
{
    // 远端对象名只用于请求，不参与本地路径计算。成功后由恢复流程接管临时文件。
    internal static async Task<(RemoteBackupResult Result, string? FilePath)> DownloadToTempAsync(
        this IRemoteBackupClient client, string remoteName, CancellationToken cancellationToken = default)
    {
        var path = Path.GetTempFileName();
        var keepFile = false;
        try
        {
            var result = await client.DownloadAsync(remoteName, path, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            keepFile = result.Success;
            return (result, keepFile ? path : null);
        }
        finally
        {
            if (!keepFile)
                File.Delete(path);
        }
    }
}
