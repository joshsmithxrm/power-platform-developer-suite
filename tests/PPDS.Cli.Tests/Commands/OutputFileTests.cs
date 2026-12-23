using System.CommandLine;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Query;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Query;
using Xunit;
using FormsGet = PPDS.Cli.Commands.Forms.GetCommand;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// <c>--output</c> of the five commands whose text people save (#2527): the file is UTF-8 and exact, and a file that
/// exists is never replaced.
/// </summary>
[Collection(EnvironmentVariableMutatingCollection.Name)]
[Trait("Category", "Unit")]
public sealed class OutputFileTests : IDisposable
{
    private const string Xml = "<form a='Größe € 漢字'>\n</form>";

    private static readonly string[] Variables =
        ["PPDS_CONFIG_DIR", "PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID", "PPDS_ENVIRONMENT_URL"];

    private readonly Dictionary<string, string?> _previous = Variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-output-file-");
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    public OutputFileTests()
    {
        foreach (var name in Variables) Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _folder.FullName);
        Console.SetOut(_out);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        _folder.Delete(recursive: true);
    }

    private string SavedFile => Path.Combine(_folder.FullName, "saved.txt");

    public static TheoryData<string, string> Lines() => new()
    {
        { "forms get --entity account --form sample", "--raw" },
        { "views get --entity account --view sample", "--raw" },
        { "model-driven-app sitemap --app sample", "--raw" },
        { "query sql --file absent.sql", "--output-format Csv" },
        { "query fetch --file absent.xml", "--output-format Csv" },
    };

    [Theory]
    [MemberData(nameof(Lines))]
    public async Task AFileThatExists_IsRefusedBeforeAnythingElse_AndStaysAsItIs(string line, string needed)
    {
        File.WriteAllText(SavedFile, "mine");

        var exit = await RunAsync($"{line} {needed} --output {{file}}");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("already exists, and --output does not replace files.", _error.ToString());
        Assert.Equal("mine", File.ReadAllText(SavedFile));
    }

    [Theory]
    [MemberData(nameof(Lines))]
    public async Task AMissingFolder_IsRefused(string line, string needed)
    {
        var exit = await RunAsync($"{line} {needed} --output {Path.Combine(_folder.FullName, "absent", "saved.txt")}");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Contains("The folder of", _error.ToString());
    }

    [Fact]
    public async Task AFolder_IsRefused()
    {
        var exit = await RunAsync($"query sql --file absent.sql -f csv --output {_folder.FullName}");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("is a folder. Name a new file.", _error.ToString());
    }

    /// <summary>Reading the value threw while the line was parsed, so a mistyped value ended with exit code 2 instead of 3.</summary>
    [Theory]
    [InlineData("query sql --file absent.sql -f xml", "xml")]
    [InlineData("query fetch --file absent.xml -f xml", "xml")]
    [InlineData("forms get --entity account --form sample --raw=maybe", "maybe")]
    public void AValueThatCannotBeRead_IsReportedAsWithoutTheOption(string line, string value)
    {
        var without = Assert.Single(Parse(line).Errors).Message;

        Assert.Contains(value, without);
        Assert.Equal(without, Assert.Single(Parse($"{line} --output {{file}}").Errors).Message);
    }

    [Theory]
    [MemberData(nameof(Lines))]
    public void WithoutTheOptionItNeeds_OrWithoutAName_ItIsRefused(string line, string needed)
    {
        Assert.Contains($"Add {needed}.", Assert.Single(Parse($"{line} -o {{file}}").Errors).Message);
        Assert.Equal("--output needs a file name.", Assert.Single(Parse($"{line} {needed} --output ").Errors).Message);
        Assert.NotEmpty(Parse($"{line} {needed} --output=").Errors);
        Assert.Empty(Parse($"{line} {needed} -o {{file}}").Errors);
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("Json")]
    public async Task AForm_IsSavedExactly(string format)
    {
        var forms = new Mock<IFormService>();
        forms.Setup(s => s.GetAsync("account", "sample", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FormDetail(Guid.Empty, "sample", 2, "Main", false, null, [], Xml));
        var command = FormsGet.Create((_, _, _, _) => Task.FromResult(Services(forms.Object)));

        var exit = await command.Parse(
            ["--entity", "account", "--form", "sample", "--unpublished", "--raw", "--output", SavedFile, "--output-format", format]).InvokeAsync();

        Assert.True(exit == ExitCodes.Success, _error.ToString());
        Assert.Equal(new UTF8Encoding(false).GetBytes(Xml), File.ReadAllBytes(SavedFile));
        if (format == "Json")
            Assert.Equal(SavedFile, JsonDocument.Parse(_out.ToString()).RootElement.GetProperty("data").GetProperty("path").GetString());
        else
            Assert.Contains($"Saved to {SavedFile}", _error.ToString());
        Assert.DoesNotContain("<form", _out.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryRows_AreSaved_UnlessSomeAreMissing(bool cut)
    {
        var executor = new Mock<IQueryExecutor>();
        executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueryResult
            {
                EntityLogicalName = "account", Columns = [new QueryColumn { LogicalName = "name" }], Count = 1, MoreRecords = cut,
                Records = [new Dictionary<string, QueryValue> { ["name"] = QueryValue.Simple("Größe €") }]
            });
        var command = FetchCommand.Create(_ => Task.FromResult(Services(executor.Object)));

        var exit = await command.Parse(["<fetch><entity name='account'/></fetch>", "-f", "csv", "-o", SavedFile]).InvokeAsync();

        Assert.Equal(!cut, File.Exists(SavedFile));
        Assert.Equal(cut, exit != ExitCodes.Success);
        if (!cut)
            Assert.Equal(new UTF8Encoding(false).GetBytes($"name{Environment.NewLine}Größe €{Environment.NewLine}"), File.ReadAllBytes(SavedFile));
        Assert.DoesNotContain("Größe", _out.ToString());
    }

    private static ServiceProvider Services<T>(T service) where T : class => new ServiceCollection()
        .AddSingleton(service)
        .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = "https://example.invalid" })
        .BuildServiceProvider();

    private ParseResult Parse(string line) => Program.CreateRootCommand(includeInternal: false)
        .Parse([.. line.Split(' ').Select(part => part.Replace("{file}", SavedFile))]);

    private Task<int> RunAsync(string line) => Parse(line).InvokeAsync();
}
