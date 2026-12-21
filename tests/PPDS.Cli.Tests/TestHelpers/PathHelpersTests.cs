namespace PPDS.Cli.Tests.TestHelpers;

using System.IO;
using Xunit;

public class PathHelpersTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FindRepoRoot_SelectsNearestCompleteCheckout(bool hasSolution, bool hasProject)
    {
        var outer = Directory.CreateTempSubdirectory("ppds-root-");
        try
        {
            CreateMarkers(outer, true, true);
            var nested = outer.CreateSubdirectory("nested checkout");
            CreateMarkers(nested, hasSolution, hasProject);
            var output = nested.CreateSubdirectory("output");
            output.CreateSubdirectory(".claude");

            var root = PathHelpers.FindRepoRoot(output);

            Assert.Equal(hasSolution && hasProject ? nested.FullName : outer.FullName, root);
        }
        finally
        {
            outer.Delete(recursive: true);
        }
    }

    private static void CreateMarkers(DirectoryInfo directory, bool solution, bool project)
    {
        if (solution)
            File.WriteAllText(Path.Combine(directory.FullName, "PPDS.sln"), "");
        if (project)
        {
            var tests = directory.CreateSubdirectory(Path.Combine("tests", "PPDS.Cli.Tests"));
            File.WriteAllText(Path.Combine(tests.FullName, "PPDS.Cli.Tests.csproj"), "");
        }
    }
}
