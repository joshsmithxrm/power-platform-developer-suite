namespace PPDS.Cli.Services.UpdateCheck;

/// <summary>The ways a PPDS program can be installed. Each is updated in another way.</summary>
public enum InstallKind
{
    /// <summary>A global .NET tool (<c>dotnet tool install -g</c>).</summary>
    GlobalTool,

    /// <summary>A .NET tool in a folder of its own (<c>dotnet tool install --tool-path</c>).</summary>
    ToolPath,

    /// <summary>
    /// Run from the NuGet package folder: a local .NET tool, named in a tool manifest, or one started with <c>dnx</c>
    /// (<c>dotnet tool exec</c>). The folder does not tell which.
    /// </summary>
    LocalTool,

    /// <summary>The CLI inside PPDS for VS Code.</summary>
    VsCodeExtension,

    /// <summary>Anything else, such as the file downloaded from GitHub.</summary>
    Other
}

/// <summary>How a PPDS program is installed, and so how the user updates it.</summary>
/// <param name="PackageId">The NuGet package the program comes from.</param>
/// <param name="Kind">How it is installed.</param>
/// <param name="ToolFolder">The folder given as <c>--tool-path</c>; only for <see cref="InstallKind.ToolPath"/>.</param>
public sealed record InstallLocation(string PackageId, InstallKind Kind, string? ToolFolder = null)
{
    /// <summary>The CLI's package on nuget.org.</summary>
    public const string CliPackageId = "PPDS.Cli";

    /// <summary>The MCP server's package on nuget.org.</summary>
    public const string McpPackageId = "PPDS.Mcp";

    // VS Code names the folder of an installed extension <publisher>.<name>-<version>[-<platform>].
    private const string ExtensionFolderPrefix = "joshsmithxrm.power-platform-developer-suite-";

    /// <summary>Reads from the running program's folder how <paramref name="packageId"/> is installed.</summary>
    public static InstallLocation Current(string packageId) => Detect(packageId, AppContext.BaseDirectory);

    /// <summary>Reads from <paramref name="baseDirectory"/> how <paramref name="packageId"/> is installed. No I/O.</summary>
    internal static InstallLocation Detect(string packageId, string baseDirectory)
    {
        var folder = baseDirectory.Replace('\\', '/').TrimEnd('/') + "/";

        // <tools folder>/.store/<id>/<version>/<id>/<version>/tools/<framework>/any/
        var store = folder.IndexOf($"/.store/{packageId}/", StringComparison.OrdinalIgnoreCase);
        if (store >= 0)
        {
            return folder[..store].EndsWith("/.dotnet/tools", StringComparison.OrdinalIgnoreCase)
                ? new InstallLocation(packageId, InstallKind.GlobalTool)
                : new InstallLocation(packageId, InstallKind.ToolPath, baseDirectory[..store]);
        }

        // <package folder>/<id>/<version>/tools/<framework>/any/
        var parts = folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var package = Array.FindLastIndex(parts, part => part.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (package >= 0 && package + 2 < parts.Length && parts[package + 2].Equals("tools", StringComparison.OrdinalIgnoreCase))
            return new InstallLocation(packageId, InstallKind.LocalTool);

        if (parts.Length >= 2 && parts[^1].Equals("bin", StringComparison.OrdinalIgnoreCase)
            && parts[^2].StartsWith(ExtensionFolderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new InstallLocation(packageId, InstallKind.VsCodeExtension);
        }

        return new InstallLocation(packageId, InstallKind.Other);
    }

    /// <summary>Says how to update to <paramref name="version"/>, to go after a colon or in brackets.</summary>
    /// <param name="version">The version to update to.</param>
    /// <param name="option">What <c>dotnet tool update</c> needs to install that version, such as <c>--prerelease</c>, or null.</param>
    public string HowToUpdate(string version, string? option = null)
    {
        var suffix = option is null ? "" : $" {option}";
        return Kind switch
        {
            InstallKind.GlobalTool => $"run in your home folder: dotnet tool update {PackageId} -g{suffix}",
            InstallKind.ToolPath => $"run in your home folder: dotnet tool update {PackageId} --tool-path \"{ToolFolder}\"{suffix}",
            InstallKind.LocalTool => $"run in the folder of your tool manifest: dotnet tool update {PackageId}{suffix}, or with dnx, start {PackageId}@{version}",
            InstallKind.VsCodeExtension => "update the extension PPDS for VS Code",
            // Only the CLI is offered as a file, on the release page of its tag.
            _ when PackageId == CliPackageId =>
                $"download: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/v{version}",
            _ => $"get it from https://www.nuget.org/packages/{PackageId}/{version}"
        };
    }
}
