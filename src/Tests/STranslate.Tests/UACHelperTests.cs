using STranslate.Core;
using STranslate.Helpers;
using System.Xml.Linq;

namespace STranslate.Tests;

public class UACHelperTests
{
    private const string AppPath = @"C:\翻译 & Tools\STranslate.exe";

    [Theory]
    [InlineData(StartMode.Normal, "direct")]
    [InlineData(StartMode.Admin, "elevated")]
    [InlineData(StartMode.SkipUACAdmin, "task")]
    public void PluginRestartWaitsWithoutKillingTheProcessTree(StartMode mode, string hostMode)
    {
        var target = mode == StartMode.SkipUACAdmin ? Constant.TaskName : DataLocation.AppExePath;

        var args = UACHelper.BuildRestartArguments(mode, waitOnly: true);

        Assert.Equal(new[]
        {
            "start", "-m", hostMode, "-t", target,
            "--wait-pid", Environment.ProcessId.ToString(), "--wait-only"
        }, args);
    }

    [Theory]
    [InlineData(StartMode.Admin, "elevated")]
    [InlineData(StartMode.SkipUACAdmin, "task")]
    public void StartupElevationRetainsTheExistingTimeout(StartMode mode, string hostMode)
    {
        var target = mode == StartMode.SkipUACAdmin ? Constant.TaskName : DataLocation.AppExePath;
        var args = UACHelper.BuildRestartArguments(mode, waitOnly: false);

        Assert.Equal(new[]
        {
            "start", "-m", hostMode, "-t", target,
            "--wait-pid", Environment.ProcessId.ToString(), "--wait-timeout", "6"
        }, args);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("PT72H", true)]
    [InlineData("P3D", true)]
    [InlineData("PT0S", false)]
    [InlineData("PT1H30M", false)]
    [InlineData("invalid", false)]
    public void SameCommandOnlyMigratesTheLegacyTimeLimit(string? duration, bool shouldRecreate)
    {
        var limit = duration is null ? null : new XElement("ExecutionTimeLimit", duration);
        var xml = $"""
            <Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Settings>{limit}</Settings>
              <Actions><Exec><Command>"c:\翻译 &amp; tools\STranslate.exe"</Command></Exec></Actions>
            </Task>
            """;

        Assert.Equal(shouldRecreate, UACHelper.ShouldRecreateTask(xml, AppPath));
    }

    [Fact]
    public void NewTaskIsReusableOnlyForTheSameExecutable()
    {
        var config = new UACHelper.TaskConfiguration { ExecutablePath = AppPath };
        var xml = UACHelper.CreateTaskXml(config);

        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.False(UACHelper.ShouldRecreateTask(xml, AppPath));
        Assert.True(UACHelper.ShouldRecreateTask(xml, @"C:\翻译 & Tools\STranslate"));
    }

    [Theory]
    [InlineData(15, "PT15M")]
    [InlineData(90, "PT1H30M")]
    [InlineData(4320, "P3D")]
    public void ExplicitTimeLimitKeepsItsDuration(int minutes, string expected)
    {
        var config = new UACHelper.TaskConfiguration
        {
            ExecutablePath = AppPath,
            ExecutionTimeLimit = TimeSpan.FromMinutes(minutes)
        };

        Assert.Contains($"<ExecutionTimeLimit>{expected}</ExecutionTimeLimit>", UACHelper.CreateTaskXml(config));
    }
}
