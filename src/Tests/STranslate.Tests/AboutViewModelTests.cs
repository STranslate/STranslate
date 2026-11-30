using STranslate.Core;
using STranslate.ViewModels.Pages;

namespace STranslate.Tests;

public class AboutViewModelTests
{
    [Fact]
    public void OpeningSettingsAndReselectingProviderKeepSavedOverrides()
    {
        var settings = new Settings();
        var backup = settings.Backup;
        backup.S3Provider = S3ProviderType.CloudflareR2;
        backup.S3Region = "saved-region";
        backup.S3Endpoint = "https://example.test";
        backup.S3ForcePathStyle = true;

        var model = CreateModel(settings);
        Assert.Equal(S3ProviderType.CloudflareR2, model.SelectedS3Provider);
        model.SelectedS3Provider = S3ProviderType.CloudflareR2;

        Assert.Equal("saved-region", backup.S3Region);
        Assert.Equal("https://example.test", backup.S3Endpoint);
        Assert.True(backup.S3ForcePathStyle);
    }

    [Fact]
    public void ChangingBoundSelectionAppliesNewProviderPresetAndKeepsCredentials()
    {
        var settings = new Settings();
        var backup = settings.Backup;
        backup.S3Endpoint = "https://example.test";
        backup.S3Bucket = "bucket";
        backup.S3AccessKey = "access";
        backup.S3SecretKey = "secret";
        var model = CreateModel(settings);

        model.SelectedS3Provider = S3ProviderType.Minio;
        Assert.Equal(S3ProviderType.Minio, backup.S3Provider);
        Assert.True(backup.S3ForcePathStyle);
        Assert.Equal("https://example.test", backup.S3Endpoint);

        model.SelectedS3Provider = S3ProviderType.CloudflareR2;
        Assert.Equal("auto", backup.S3Region);
        Assert.False(backup.S3ForcePathStyle);

        backup.S3Region = "my-region";
        backup.S3ForcePathStyle = true;
        model.SelectedS3Provider = S3ProviderType.Custom;
        Assert.Equal("my-region", backup.S3Region);
        Assert.True(backup.S3ForcePathStyle);
        Assert.Equal("https://example.test", backup.S3Endpoint);

        model.SelectedS3Provider = S3ProviderType.AwsS3;
        Assert.Equal(string.Empty, backup.S3Endpoint);
        Assert.Equal("us-east-1", backup.S3Region);
        Assert.False(backup.S3ForcePathStyle);
        Assert.Equal("bucket", backup.S3Bucket);
        Assert.Equal("access", backup.S3AccessKey);
        Assert.Equal("secret", backup.S3SecretKey);
    }

    [Fact]
    public async Task SettingsCommandsSkipDialogsWhenDetachedFromWindow()
    {
        var model = CreateModel(new Settings());
        await model.BackupCommand.ExecuteAsync(null);
        await model.RestoreCommand.ExecuteAsync(null);
        await model.TogglePortableModeCommand.ExecuteAsync(null);
    }

    private static AboutViewModel CreateModel(Settings settings) =>
        new(settings, null!, null!, null!, null!, null!, null!, null!, null!);
}
