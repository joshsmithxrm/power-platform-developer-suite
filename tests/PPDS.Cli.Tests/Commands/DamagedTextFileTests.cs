using System.CommandLine;
using System.Text;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// A file in an old Windows encoding is refused before the command connects. Before, each byte that is not UTF-8 was
/// stored or sent as a replacement character, without a message (#2527).
/// </summary>
[Collection(EnvironmentVariableMutatingCollection.Name)]
[Trait("Category", "Unit")]
public sealed class DamagedTextFileTests : IDisposable
{
    private static readonly string[] Variables =
        ["PPDS_CONFIG_DIR", "PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID", "PPDS_ENVIRONMENT_URL"];

    private readonly Dictionary<string, string?> _previous = Variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-encoding-");
    private readonly TextWriter _out = Console.Out;
    private readonly TextWriter _error = Console.Error;

    public DamagedTextFileTests()
    {
        foreach (var name in Variables) Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _folder.FullName);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        Console.SetOut(_out);
        Console.SetError(_error);
        _folder.Delete(recursive: true);
    }

    [Theory]
    [InlineData("forms set-xml --form sample --entity account --xml {file}", "<form a='Größe'/>")]
    [InlineData("model-driven-app set-sitemap-xml --app sample --xml {file}", "<SiteMap a='Größe'/>")]
    [InlineData("views set-fetchxml --view sample --entity account --fetchxml {file}", "<fetch a='Größe'/>")]
    [InlineData("views set-filter --view sample --entity account --filter-file {file}", "<filter a='Größe'/>")]
    [InlineData("api request --path /api/data/v9.2/accounts --method POST --body-file {file}", "{\"name\":\"Größe\"}")]
    [InlineData("query fetch --file {file}", "<fetch a='Größe'/>")]
    [InlineData("query sql --file {file}", "SELECT name FROM account WHERE name = 'Größe'")]
    [InlineData("plugins deploy --config {file}", "{\"version\":\"1.0\",\"assemblies\":[{\"name\":\"Größe\"}]}")]
    public async Task IsRefusedBeforeConnecting(string line, string content)
    {
        var file = Path.Combine(_folder.FullName, "damaged.txt");
        File.WriteAllBytes(file, Encoding.Latin1.GetBytes(content));
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);

        var exit = await Program.CreateRootCommand(includeInternal: false)
            .Parse([.. line.Split(' ').Select(part => part.Replace("{file}", file))]).InvokeAsync();

        Assert.Contains("The file 'damaged.txt' is not valid UTF-8 text (line 1). Save it as UTF-8 and try again.", error.ToString());
        Assert.Equal(ExitCodes.InvalidArguments, exit);
    }
}
