using System.IO;

namespace STranslate.Tests;

public class VelopackStartupTests
{
    [Theory]
    [InlineData("--veloapp-install")]
    [InlineData("--veloapp-obsolete")]
    [InlineData("--veloapp-updated")]
    [InlineData("--veloapp-uninstall")]
    public void InstallerCallbacksBypassSingleInstanceOnlyAsFirstArgument(string hook)
    {
        Assert.True(App.IsVelopackHook([hook, "2.0.1"]));
        Assert.False(App.IsVelopackHook(["--translate", hook]));
        Assert.False(App.IsVelopackHook([hook + "-other"]));
    }

    [Fact]
    public void NormalAndPostInstallLaunchesStillRequireSingleInstance()
    {
        Assert.False(App.IsVelopackHook([]));
        Assert.False(App.IsVelopackHook(["--veloapp-firstrun"]));
        Assert.False(App.IsVelopackHook(["--veloapp-restarted"]));
    }

    [Fact]
    public void UpdateMovesPortableSettingsOnlyIntoAnEmptyDestination()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(root.FullName, "STranslateTmpConfig");
            var target = Path.Combine(root.FullName, "PortableConfig");
            var original = Path.Combine(source, "Settings", "Settings.json");
            var restored = Path.Combine(target, "Settings", "Settings.json");
            App.RestorePortableConfig(source, target);
            Assert.False(Directory.Exists(target));
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            File.WriteAllText(original, "previous");
            Directory.CreateDirectory(target);
            App.RestorePortableConfig(source, target);
            Assert.False(Directory.Exists(source));
            Assert.Equal("previous", File.ReadAllText(restored));

            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            File.WriteAllText(original, "pending");
            Assert.Throws<IOException>(() => App.RestorePortableConfig(source, target));
            Assert.Equal("pending", File.ReadAllText(original));
            Assert.Equal("previous", File.ReadAllText(restored));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
