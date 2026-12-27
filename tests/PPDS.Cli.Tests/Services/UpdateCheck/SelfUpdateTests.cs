using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;

namespace PPDS.Cli.Tests.Services.UpdateCheck;

public sealed class SelfUpdateTests
{
    [Fact]
    public void ResolveDotnetPath_FindsDotnet()
    {
        var path = UpdateCheckService.ResolveDotnetPath();
        Assert.NotNull(path);
        Assert.True(File.Exists(path), $"Dotnet not found at: {path}");
        Assert.Contains("dotnet", Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveDotnetPath_DoesNotReturnAppHostShim()
    {
        var path = UpdateCheckService.ResolveDotnetPath();
        Assert.NotNull(path);
        // Must NOT return ppds.exe (the apphost shim)
        Assert.DoesNotContain("ppds", Path.GetFileName(path!), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A copy that isn't the global tool must not update the global one. It says how to update itself.</summary>
    [Theory]
    [InlineData("/home/me/.dotnet/tools-old/.store/ppds.cli/1.0.0/ppds.cli/1.0.0/tools/net10.0/any/", "--tool-path \"/home/me/.dotnet/tools-old\"")]
    [InlineData("/home/me/.nuget/packages/ppds.cli/1.0.0/tools/net10.0/any/", "in the folder of your tool manifest")]
    [InlineData("/opt/ppds/", "/releases/tag/v9.9.9")]
    public async Task UpdateAsync_LeavesTheGlobalToolAloneWhenAnotherCopyRuns(string folder, string expected)
    {
        var temp = Directory.CreateTempSubdirectory("ppds-test-").FullName;
        try
        {
            var cache = Path.Combine(temp, "update-check.json");
            await File.WriteAllTextAsync(cache, $$"""
                {"currentVersion":"1.0.0","latestStableVersion":"9.9.9","stableUpdateAvailable":true,"updateCommand":"x","checkedAt":"{{DateTimeOffset.UtcNow:O}}"}
                """);
            var service = new UpdateCheckService(cachePath: cache, statusPath: Path.Combine(temp, "update-status.json"))
            {
                RunningVersion = "1.0.0",
                Install = InstallLocation.Detect(InstallLocation.CliPackageId, folder)
            };

            var result = await service.UpdateAsync(UpdateChannel.Current);

            Assert.True(result.IsNonGlobalInstall);
            Assert.False(result.Success);
            Assert.Contains(expected, result.ErrorMessage);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    /// <summary>The global tool says that it was updated only when it was.</summary>
    [Theory]
    [InlineData(true, "2.1.1", "2.1.1+abc", "Successfully updated to 2.1.1.")]
    [InlineData(true, "2.1.1", "2.1.0+abc", "The update to 2.1.1 ended without an error, but this is still 2.1.0. ")]
    [InlineData(false, "2.1.1", "2.1.0", "Update failed. ")]
    public void FormatUpdateStatus_ComparesTheRunningVersion(bool success, string target, string running, string expected)
        => Assert.StartsWith(expected, StartupUpdateNotifier.FormatUpdateStatus(success, target, running));

    [Fact]
    public void UpdateScriptWriter_GeneratesScript()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ppds-test-{Guid.NewGuid():N}");
        var statusPath = Path.Combine(tempDir, "status.json");
        var lockPath = Path.Combine(tempDir, "update.lock");

        try
        {
            var scriptPath = UpdateScriptWriter.WriteScript(
                "dotnet", "tool update PPDS.Cli -g", "1.0.0",
                12345, statusPath, lockPath);

            Assert.True(File.Exists(scriptPath));
            var content = File.ReadAllText(scriptPath);
            Assert.Contains("dotnet", content);
            Assert.Contains("tool update PPDS.Cli -g", content);
            Assert.Contains("12345", content); // parent PID
            Assert.Contains(statusPath, content);
            Assert.Contains(lockPath, content);

            if (OperatingSystem.IsWindows())
                Assert.EndsWith(".cmd", scriptPath);
            else
                Assert.EndsWith(".sh", scriptPath);

            // Cleanup
            File.Delete(scriptPath);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    /// <summary>
    /// The package for every system is built on Windows, where the source file has Windows line endings. sh stops on
    /// those (#2544). This runs on every system and fails without the fix on a Windows build.
    /// </summary>
    [Fact]
    public void GenerateUnixScript_HasUnixLineEndings()
    {
        var script = UpdateScriptWriter.GenerateUnixScript(
            "/usr/bin/dotnet", "tool update PPDS.Cli -g", "1.0.0",
            12345, "/home/me/.ppds/update-status.json", "/home/me/.ppds/update.lock", "/tmp/ppds-update.sh");

        Assert.DoesNotContain('\r', script);
        Assert.StartsWith("#!/bin/sh\n", script, StringComparison.Ordinal);
        Assert.Contains("; then\n", script, StringComparison.Ordinal);
    }

    /// <summary>The script runs the programs of Windows, whatever the current folder holds.</summary>
    [Fact]
    public void GenerateWindowsScript_NamesTheProgramsOfWindowsByFullPath()
    {
        var script = UpdateScriptWriter.GenerateWindowsScript(
            @"C:\Program Files\dotnet\dotnet.exe", "tool update PPDS.Cli -g", "1.0.0", 12345, "status.json", "update.lock", @"C:\Windows\System32");

        foreach (var program in new[] { "tasklist", "find", "timeout" })
        {
            var uses = System.Text.RegularExpressions.Regex.Matches(script, $@"\S*\b{program}\b\S*");
            Assert.Equal($"\"C:\\Windows\\System32\\{program}.exe\"", Assert.Single(uses).Value);
        }
    }

    [Fact]
    public void UpdateScriptWriter_NullTargetVersion_UsesUnknown()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ppds-test-{Guid.NewGuid():N}");
        var statusPath = Path.Combine(tempDir, "status.json");
        var lockPath = Path.Combine(tempDir, "update.lock");

        try
        {
            var scriptPath = UpdateScriptWriter.WriteScript(
                "dotnet", "tool update PPDS.Cli -g", null,
                12345, statusPath, lockPath);

            var content = File.ReadAllText(scriptPath);
            Assert.Contains("unknown", content);

            // Cleanup
            File.Delete(scriptPath);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
