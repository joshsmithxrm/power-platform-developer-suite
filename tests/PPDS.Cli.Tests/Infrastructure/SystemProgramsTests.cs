using System.Diagnostics;
using System.IO.Compression;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.UpdateCheck;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>Programs are started from where they are installed, not from the current folder. Runs alone: it changes that folder and the PATH.</summary>
[Collection(SystemProgramsCollection.Name)]
[Trait("Category", "Unit")]
public sealed class SystemProgramsTests : IDisposable
{
    private readonly string _currentBefore = Directory.GetCurrentDirectory();
    private readonly string? _pathBefore = Environment.GetEnvironmentVariable("PATH");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ppds-programs-{Guid.NewGuid():N}");
    private readonly string _current;
    private readonly string _installed;

    public SystemProgramsTests()
    {
        _current = Directory.CreateDirectory(Path.Combine(_root, "current")).FullName;
        _installed = Directory.CreateDirectory(Path.Combine(_root, "installed")).FullName;
        Directory.SetCurrentDirectory(_current);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_currentBefore);
        Environment.SetEnvironmentVariable("PATH", _pathBefore);
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A program that leaves a file behind when it runs.</summary>
    private static string Program(string folder, string name)
    {
        var path = Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(path, $"#!/bin/sh\necho \"$@\" > \"{path}.ran\"\necho from-{Path.GetFileName(folder)}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public void TheShellIsAFullPath()
    {
        Assert.True(Path.IsPathFullyQualified(SystemPrograms.Shell));
        Assert.True(File.Exists(SystemPrograms.Shell));
    }

    [Fact]
    public void AProgramIsTakenFromAFullPathEntryOnly()
    {
        Program(_current, "ppds-test-program");
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, ".", "", _installed));
        Assert.Null(SystemPrograms.FindOnPath("ppds-test-program"));

        var installed = Program(_installed, "ppds-test-program");
        Assert.Equal(installed, SystemPrograms.FindOnPath("ppds-test-program"));
    }

    [Fact]
    public void AFileThatCannotRunIsNoProgram()
    {
        if (OperatingSystem.IsWindows()) return; // Windows has no such permission.
        File.WriteAllText(Path.Combine(_installed, "ppds-test-program"), "text");
        Environment.SetEnvironmentVariable("PATH", _installed);

        Assert.Null(SystemPrograms.FindOnPath("ppds-test-program"));
    }

    /// <summary>
    /// Runs the real program: .NET also looks for a bare name next to the running program, and beside the test's own there is a dotnet.
    /// </summary>
    [Fact]
    public async Task LogsDumpRunsTheInstalledDotnet()
    {
        Program(_current, "dotnet");
        var folderFile = Path.Combine(_current, "global.json"); // dotnet --info names the global.json in use
        File.WriteAllText(folderFile, """{ "sdk": { "allowPrerelease": false } }""");
        var output = Directory.CreateDirectory(Path.Combine(_root, "output")).FullName;
        var ppds = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ppds.exe" : "ppds"),
            ["logs", "dump", "--output", output])
        {
            WorkingDirectory = _current,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        ppds.Environment["PPDS_CONFIG_DIR"] = _root;
        ppds.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(UpdateCheckService.ResolveDotnetPath());

        using var process = Process.Start(ppds)!;
        var streams = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode == 0, string.Join('\n', await streams));

        using var archive = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(output, "*.zip")));
        using var reader = new StreamReader(archive.GetEntry("diagnostics.txt")!.Open());
        var text = await reader.ReadToEndAsync();
        Assert.Contains("RID:", text[text.IndexOf("=== dotnet --info ===", StringComparison.Ordinal)..]);
        Assert.False(File.Exists(Path.Combine(_current, "dotnet.ran")));
        Assert.Contains("global.json file:", text);
        Assert.DoesNotContain(folderFile, text);
    }

    /// <summary>Starts a script the way an update does. It writes the folder that dotnet would start in.</summary>
    [Fact]
    public async Task TheUpdateDoesNotStartInTheCurrentFolder()
    {
        var seen = Path.Combine(_installed, "folder.txt");
        var script = Path.Combine(_installed, OperatingSystem.IsWindows() ? "update.cmd" : "update.sh");
        File.WriteAllText(script, OperatingSystem.IsWindows() ? $"@cd > \"{seen}\"" : $"#!/bin/sh\npwd > \"{seen}\"\n");

        using var process = Process.Start(UpdateCheckService.UpdateStartInfo(script))!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

        var folder = File.ReadAllText(seen).Trim();
        Assert.True(Path.IsPathFullyQualified(folder));
        Assert.False(folder.EndsWith(Path.GetFileName(_root) + Path.DirectorySeparatorChar + "current", StringComparison.OrdinalIgnoreCase), folder);
    }

    [Fact]
    public void TheBrowserIsOpenedByTheInstalledProgram()
    {
        if (!OperatingSystem.IsLinux()) return; // Elsewhere this would open the browser.
        Program(_current, "xdg-open");
        var installed = Program(_installed, "xdg-open");
        Environment.SetEnvironmentVariable("PATH", _installed + Path.PathSeparator + _pathBefore);

        Assert.True(new DefaultBrowserLauncher().OpenUrl("https://example.test/"));

        Assert.True(SpinWait.SpinUntil(() => File.Exists(installed + ".ran"), TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(Path.Combine(_current, "xdg-open.ran")));
    }
}

/// <summary>The current folder and the PATH belong to the whole process.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SystemProgramsCollection
{
    public const string Name = "Current folder and PATH (process-wide)";
}
