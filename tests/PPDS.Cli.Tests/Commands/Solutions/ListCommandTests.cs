using PPDS.Cli.Commands.Solutions;
using PPDS.Cli.Services.Solutions;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Solutions;

public class ListCommandTests
{
    [Fact]
    public void WriteTable_LongUniqueName_IsShownInFullWithAlignedColumns()
    {
        var longName = "contoso_" + new string('x', 37);
        Assert.Equal(45, longName.Length);

        var lines = Render(
            CreateSolution(longName, "Long solution", "1.0.0.1", isManaged: true, "Contoso"),
            CreateSolution("short", "Short solution", "2.0.0.2", isManaged: false, "Fabrikam"));

        var header = lines[0];
        var longRow = lines[2];
        var shortRow = lines[3];

        Assert.Contains(longName, longRow, StringComparison.Ordinal);
        Assert.DoesNotContain("...", longRow, StringComparison.Ordinal);

        AssertSameOffset((header, "Version"), (longRow, "1.0.0.1"), (shortRow, "2.0.0.2"));
        AssertSameOffset((header, "Publisher"), (longRow, "Contoso"), (shortRow, "Fabrikam"));
        AssertSameOffset((header, "Managed"), (longRow, "Yes"), (shortRow, "No"));
    }

    [Fact]
    public void WriteTable_ShortUniqueNames_KeepsMinimumColumnWidth()
    {
        var lines = Render(CreateSolution("short", "Short solution", "2.0.0.2", isManaged: false, "Fabrikam"));

        Assert.Equal(72, lines[0].IndexOf("Version", StringComparison.Ordinal));
        Assert.Equal(120, lines[1].Length);
        Assert.Equal(72, lines[2].IndexOf("2.0.0.2", StringComparison.Ordinal));
    }

    private static string[] Render(params SolutionInfo[] solutions)
    {
        using var output = new StringWriter();
        ListCommand.WriteTable(output, solutions);
        return output.ToString().Split(Environment.NewLine);
    }

    private static void AssertSameOffset(params (string Line, string Text)[] cells)
    {
        var offsets = cells.Select(c => c.Line.IndexOf(c.Text, StringComparison.Ordinal)).ToArray();

        Assert.DoesNotContain(-1, offsets);
        Assert.Single(offsets.Distinct());
    }

    private static SolutionInfo CreateSolution(
        string uniqueName, string friendlyName, string version, bool isManaged, string publisher) =>
        new(Guid.NewGuid(), uniqueName, friendlyName, version, isManaged, publisher,
            Description: null, CreatedOn: null, ModifiedOn: null, InstalledOn: null);
}
