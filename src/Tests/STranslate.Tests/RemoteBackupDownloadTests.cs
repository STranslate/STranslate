using STranslate.Services;
using System.IO;

namespace STranslate.Tests;

public class RemoteBackupDownloadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDownloadPreservesExistingLocalFileAndDeletesPartialFile(bool throwOnFailure)
    {
        // 使用普通的远端文件名，在当前目录创建同名文件，不修改进程工作目录。
        var remoteName = $"backup-{Guid.NewGuid():N}.zip";
        await File.WriteAllTextAsync(remoteName, "original");
        string? destination = null;
        try
        {
            using var client = new DownloadClient(async (name, path) =>
            {
                Assert.Equal(remoteName, name);
                destination = path;
                await File.WriteAllTextAsync(path, "partial");
                return throwOnFailure ? throw new IOException("disconnected") : RemoteBackupResult.Fail(503, "unavailable");
            });

            if (throwOnFailure)
                await Assert.ThrowsAsync<IOException>(() => client.DownloadToTempAsync(remoteName));
            else
            {
                var (result, path) = await client.DownloadToTempAsync(remoteName);
                Assert.False(result.Success);
                Assert.Null(path);
            }

            Assert.Equal("original", await File.ReadAllTextAsync(remoteName));
            Assert.NotNull(destination);
            Assert.False(File.Exists(destination));
        }
        finally
        {
            File.Delete(remoteName);
            if (destination != null)
                File.Delete(destination);
        }
    }

    [Fact]
    public async Task CancellationDiscardsFileEvenIfClientReportsSuccess()
    {
        using var cancellation = new CancellationTokenSource();
        string? destination = null;
        using var client = new DownloadClient(async (_, path) =>
        {
            destination = path;
            await File.WriteAllTextAsync(path, "archive");
            cancellation.Cancel();
            return RemoteBackupResult.Ok();
        });

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadToTempAsync("archive.zip", cancellation.Token));
            Assert.NotNull(destination);
            Assert.False(File.Exists(destination));
        }
        finally
        {
            if (destination != null)
                File.Delete(destination);
        }
    }

    [Fact]
    public async Task SuccessfulDownloadsOfSameKeyHaveSeparateTemporaryFiles()
    {
        using var client = new DownloadClient(async (_, path) =>
        {
            await File.WriteAllTextAsync(path, "archive");
            return RemoteBackupResult.Ok();
        });
        var paths = new List<string>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var (result, path) = await client.DownloadToTempAsync("subfolder/archive.zip");
                Assert.True(result.Success);
                Assert.NotNull(path);
                paths.Add(path);
                Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Path.GetDirectoryName(path));
                Assert.Equal("archive", await File.ReadAllTextAsync(path));
            }
            Assert.NotEqual(paths[0], paths[1]);
        }
        finally
        {
            foreach (var path in paths)
                File.Delete(path);
        }
    }

    private sealed class DownloadClient(Func<string, string, Task<RemoteBackupResult>> download) : IRemoteBackupClient
    {
        public Task<RemoteBackupResult> DownloadAsync(string fileName, string localFilePath, CancellationToken cancellationToken = default)
            => download(fileName, localFilePath);
        public bool SupportsRename => false;
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteBackupResult> UploadAsync(string localFilePath, string fileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteBackupResult> DeleteAsync(string fileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteBackupResult> RenameAsync(string oldName, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
