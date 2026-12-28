using FluentAssertions;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;

namespace PPDS.Cli.Tests.Services.UpdateCheck;

public sealed class InstallLocationTests
{
    [Theory]
    [InlineData("/home/a/.dotnet/tools/.store/ppds.cli/7.1.0/ppds.cli/7.1.0/tools/net10.0/any/",
        "run in your home folder: dotnet tool update PPDS.Cli -g")]
    [InlineData(@"C:\Users\A\.dotnet\tools\.store\ppds.cli\7.1.0\ppds.cli\7.1.0\tools\net10.0\any\",
        "run in your home folder: dotnet tool update PPDS.Cli -g")]
    [InlineData(@"D:\My tools\.store\ppds.cli\7.1.0\ppds.cli\7.1.0\tools\net8.0\any\",
        "run in your home folder: dotnet tool update PPDS.Cli --tool-path \"D:\\My tools\"")]
    [InlineData("/home/a/.nuget/packages/ppds.cli/7.1.0/tools/net10.0/any/",
        "run in the folder of your tool manifest: dotnet tool update PPDS.Cli, or with dnx, start PPDS.Cli@7.1.1")]
    [InlineData(@"C:\Users\A\.vscode\extensions\joshsmithxrm.power-platform-developer-suite-7.1.0-win32-x64\bin\",
        "update the extension PPDS for VS Code")]
    [InlineData("/home/a/Downloads/",
        "download: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/v7.1.1")]
    [InlineData("/home/a/src/ppds.cli/bin/Debug/net10.0/",
        "download: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/v7.1.1")]
    public void HowToUpdate_FitsTheInstall(string folder, string expected)
    {
        InstallLocation.Detect("PPDS.Cli", folder).HowToUpdate("7.1.1").Should().Be(expected);
    }

    [Fact]
    public void HowToUpdate_AddsTheOption_AndTheMcpServerIsNoDownload()
    {
        new InstallLocation("PPDS.Cli", InstallKind.LocalTool).HowToUpdate("7.2.0-rc.1", "--prerelease")
            .Should().EndWith("dotnet tool update PPDS.Cli --prerelease, or with dnx, start PPDS.Cli@7.2.0-rc.1");
        InstallLocation.Detect("PPDS.Mcp", "/opt/server/").HowToUpdate("7.1.1")
            .Should().Be("get it from https://www.nuget.org/packages/PPDS.Mcp/7.1.1");
    }

    [Fact]
    public void OrdinaryUpdateNotice_FitsTheInstallToo()
    {
        var result = new UpdateCheckResult
        {
            CurrentVersion = "7.1.0", LatestStableVersion = "7.1.1", StableUpdateAvailable = true,
            UpdateCommand = "dotnet tool update PPDS.Cli -g"
        };

        StartupUpdateNotifier.FormatNotification(result, new InstallLocation("PPDS.Cli", InstallKind.VsCodeExtension))
            .Should().Be("Update available: 7.1.1 (update the extension PPDS for VS Code)");
    }
}
