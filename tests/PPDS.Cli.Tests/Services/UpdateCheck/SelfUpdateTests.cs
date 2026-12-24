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

    [Fact]
    public void IsGlobalToolInstall_ReturnsBool()
    {
        // In test environment, not running as global tool
        var result = UpdateCheckService.IsGlobalToolInstall();
        Assert.IsType<bool>(result);
    }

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
