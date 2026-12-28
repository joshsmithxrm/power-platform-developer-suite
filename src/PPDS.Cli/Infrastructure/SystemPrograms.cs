namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Full paths of programs that PPDS starts, so that it is always the installed one. For a bare name, .NET and Windows
/// also look in the current folder.
/// </summary>
internal static class SystemPrograms
{
    /// <summary>The shell of the operating system.</summary>
    internal static string Shell => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
        : "/bin/sh";

    /// <summary>
    /// The folder to start <c>dotnet</c> in: the user's own.
    /// </summary>
    internal static string DotnetWorkingFolder
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Directory.Exists(home) ? home : AppContext.BaseDirectory;
        }
    }

    /// <summary>The program's full path from the PATH, or null. Entries that are not full paths are skipped.</summary>
    internal static string? FindOnPath(string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, file))
            .FirstOrDefault(IsProgram);
    }

    private static bool IsProgram(string path)
        => File.Exists(path) && (OperatingSystem.IsWindows()
            || (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);
}
