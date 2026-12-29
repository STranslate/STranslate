using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using STranslate.Core;
using STranslate.Services;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace MemoryBaseline;

internal sealed partial class ScenarioRun
{
    private static int CheckLocalBackup()
    {
        Program.CheckIsolation();
        _ = Get<BackupService>();
        // 用发布包的 Host 执行与本地备份相同的归档和恢复命令，省略重启与提示文件。
        // 还原到全新目录，随本轮隔离包一起清理。
        var root = Directory.CreateTempSubdirectory("backup-").FullName;
        var archive = Path.Combine(root, "backup.zip");
        var plugins = Path.Combine(root, Constant.Plugins);
        var settings = Path.Combine(root, Constant.Settings);
        RunHost("backup", "-m", "backup", "-a", archive,
            "-f", DataLocation.PluginsDirectory, "-f", DataLocation.SettingsDirectory);
        RunHost("backup", "-m", "restore", "-a", archive,
            "-s", Constant.Plugins, "-t", plugins, "-s", Constant.Settings, "-t", settings);

        return VerifyFiles(DataLocation.PluginsDirectory, plugins) + VerifyFiles(DataLocation.SettingsDirectory, settings);

        static void RunHost(params string[] args)
        {
            var start = new ProcessStartInfo(DataLocation.HostExePath)
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            // Host 输出可能包含配置路径。
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidDataException();
        }

        static int VerifyFiles(string source, string restored)
        {
            var files = Manifest(source).ToArray();
            if (files.Length == 0 || !files.SequenceEqual(Manifest(restored))) throw new InvalidDataException();
            return files.Length;
        }

        static IEnumerable<(string, string)> Manifest(string directory) =>
            Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(path =>
            {
                using var file = File.OpenRead(path);
                return (Path.GetRelativePath(directory, path), Convert.ToHexString(SHA256.HashData(file)));
            });
    }

    // 仅首次验证 S3 时才解析 SDK 类型。生产客户端处理列表，SDK 请求在本地直接返回。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CheckS3BackupAsync()
    {
        using var client = new S3BackupClient(new OfflineS3Client(), "bucket", Constant.AppName + "/");
        if (await client.ListAsync() is not ["backup.zip"]) throw new InvalidDataException();
    }

    private sealed class OfflineS3Client() : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListObjectsV2Response { S3Objects = [new() { Key = "STranslate/backup.zip" }] });
    }
}
