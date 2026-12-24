namespace PPDS.Cli.Services.UpdateCheck;

/// <summary>
/// Generates platform-specific wrapper scripts for detached self-update.
/// The script waits for the parent ppds process to exit (unlocking .store DLLs),
/// then runs dotnet tool update, captures the result, and writes a status file.
/// </summary>
internal static class UpdateScriptWriter
{
    public static string WriteScript(
        string dotnetPath, string updateArgs, string? targetVersion,
        int parentPid, string statusPath, string lockPath)
    {
        var scriptDir = Path.GetTempPath();
        var scriptPath = OperatingSystem.IsWindows()
            ? Path.Combine(scriptDir, $"ppds-update-{Guid.NewGuid():N}.cmd")
            : Path.Combine(scriptDir, $"ppds-update-{Guid.NewGuid():N}.sh");

        var content = OperatingSystem.IsWindows()
            ? GenerateWindowsScript(dotnetPath, updateArgs, targetVersion, parentPid, statusPath, lockPath, System.Environment.SystemDirectory)
            : GenerateUnixScript(dotnetPath, updateArgs, targetVersion, parentPid, statusPath, lockPath, scriptPath);

        File.WriteAllText(scriptPath, content);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return scriptPath;
    }

    /// <summary>The script for Windows. It names the programs of Windows by their full path.</summary>
    internal static string GenerateWindowsScript(
        string dotnetPath, string updateArgs, string? targetVersion,
        int parentPid, string statusPath, string lockPath, string systemDirectory)
    {
        var safeTarget = targetVersion ?? "unknown";
        // Use tasklist to poll for parent PID exit, then run update.
        // $$""" means {{ }} is interpolation, single { } are literal.
        return $$"""
            @echo off
            :wait
            "{{systemDirectory}}\tasklist.exe" /FI "PID eq {{parentPid}}" 2>NUL | "{{systemDirectory}}\find.exe" /I "{{parentPid}}" >NUL
            if not errorlevel 1 (
                "{{systemDirectory}}\timeout.exe" /t 1 /nobreak >NUL
                goto wait
            )
            "{{dotnetPath}}" {{updateArgs}}
            set EXIT_CODE=%ERRORLEVEL%
            if %EXIT_CODE% EQU 0 (
                echo {"success":true,"exitCode":0,"targetVersion":"{{safeTarget}}"} > "{{statusPath}}"
            ) else (
                echo {"success":false,"exitCode":%EXIT_CODE%,"targetVersion":"{{safeTarget}}"} > "{{statusPath}}"
            )
            del "{{lockPath}}" 2>NUL
            del "%~f0" 2>NUL
            """;
    }

    /// <summary>
    /// The script for Linux and macOS. A raw string has the line endings of its source file, which are Windows ones when
    /// the package is built on Windows, and <c>sh</c> refuses those. So they are set here (#2544).
    /// </summary>
    internal static string GenerateUnixScript(
        string dotnetPath, string updateArgs, string? targetVersion,
        int parentPid, string statusPath, string lockPath, string scriptPath)
    {
        var safeTarget = targetVersion ?? "unknown";
        // $$""" means {{ }} is interpolation, single { } are literal.
        return $$"""
            #!/bin/sh
            while kill -0 {{parentPid}} 2>/dev/null; do sleep 1; done
            "{{dotnetPath}}" {{updateArgs}}
            EXIT_CODE=$?
            if [ $EXIT_CODE -eq 0 ]; then
                printf '{"success":true,"exitCode":0,"targetVersion":"{{safeTarget}}","timestamp":"%s"}' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "{{statusPath}}"
            else
                printf '{"success":false,"exitCode":%d,"targetVersion":"{{safeTarget}}","timestamp":"%s"}' "$EXIT_CODE" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "{{statusPath}}"
            fi
            rm -f "{{lockPath}}" "{{scriptPath}}"
            """.ReplaceLineEndings("\n");
    }
}
