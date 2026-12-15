namespace PPDS.Cli.Tests.TestHelpers;

using System.IO;

public static class PathHelpers
{
    /// <summary>Find the nearest PPDS checkout containing the solution and CLI test project.</summary>
    public static string RepoRoot() => FindRepoRoot(new DirectoryInfo(AppContext.BaseDirectory));

    internal static string FindRepoRoot(DirectoryInfo start)
    {
        for (DirectoryInfo? dir = start; dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PPDS.sln")) &&
                File.Exists(Path.Combine(dir.FullName, "tests", "PPDS.Cli.Tests", "PPDS.Cli.Tests.csproj")))
                return dir.FullName;
        }

        throw new InvalidOperationException("Could not locate the PPDS solution and CLI test project.");
    }
}
