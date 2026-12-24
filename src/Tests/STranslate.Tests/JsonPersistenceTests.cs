using STranslate.Core;
using STranslate.Plugin;
using System.IO;

namespace STranslate.Tests;

public class JsonPersistenceTests
{
    [Fact]
    public void HistoryReusesOptionsAndPreservesLegacyResultsInCompactJson()
    {
        var options = HistoryModel.JsonOption;
        var history = new HistoryModel
        {
            RawData = """
                [
                  {"ServiceID":"legacy","TransResult":{"Text":"译文<一>\n\"二\""},"TransBackResult":{"Text":"back"}},
                  {"ServiceID":"dict","DictResult":{"ResultType":"noResult"}}
                ]
                """
        };

        var json = history.RawData;
        Assert.Same(options, HistoryModel.JsonOption);
        Assert.DoesNotContain("\n", json);
        Assert.Contains("译文<一>", json);
        Assert.Contains("\"ResultType\":\"noResult\"", json);

        var restored = new HistoryModel { RawData = json };
        Assert.Collection(restored.Data,
            translation =>
            {
                Assert.Null(translation.RequestText);
                Assert.Equal("译文<一>\n\"二\"", translation.TransResult?.Text);
                Assert.Equal("back", translation.TransBackResult?.Text);
                Assert.True(translation.HasSuccessfulBackResult);
            },
            dictionary => Assert.Equal(DictionaryResultType.NoResult, dictionary.DictResult?.ResultType));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageRoundTripsSettingsAndRestoresLegacyBackupAfterCorruption(bool useAsync)
    {
        var directory = Directory.CreateTempSubdirectory("STranslate_Json_");
        var path = Path.Combine(directory.FullName, "Settings.json");
        // 旧版数字枚举仍可读，保存时应写回 camelCase 名称。
        const string original = """{"Type":1,"Address":"旧目录"}""";
        try
        {
            File.WriteAllText(path, original);
            var storage = new StorageBase<BackupSettings>(path);
            var settings = useAsync ? await storage.LoadAsync() : storage.Load();
            Assert.Equal(BackupType.WebDav, settings.Type);
            Assert.Equal("us-east-1", settings.S3Region);
            settings.Address = "新目录<一>&二";

            File.WriteAllText(path + ".tmp", new string('x', 4096));
            if (useAsync) await storage.SaveAsync();
            else storage.Save();

            var saved = File.ReadAllText(path);
            Assert.Contains("\n  \"Type\": \"webDav\"", saved);
            Assert.Contains(settings.Address, saved);
            Assert.EndsWith("}", saved);
            Assert.Equal(original, File.ReadAllText(path + ".bak"));
            var restart = new StorageBase<BackupSettings>(path);
            var loaded = useAsync ? await restart.LoadAsync() : restart.Load();
            Assert.Equal(settings.Address, loaded.Address);

            File.WriteAllText(path, "{");
            var recovery = new StorageBase<BackupSettings>(path);
            var restored = useAsync ? await recovery.LoadAsync() : recovery.Load();
            Assert.Equal(BackupType.WebDav, restored.Type);
            Assert.Equal("旧目录", restored.Address);
            Assert.Equal(original, File.ReadAllText(path));
            Assert.False(File.Exists(path + ".bak"));

            // 主文件不存在时走移动而非替换路径，同样要求临时文件已关闭。
            File.Delete(path);
            if (useAsync) await recovery.SaveAsync();
            else recovery.Save();
            Assert.Equal("旧目录", new StorageBase<BackupSettings>(path).Load().Address);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
