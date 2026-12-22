using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Query;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Query;

/// <summary>
/// The real <c>query fetch</c> command against a fake query service: stdout carries only the table, so it can be piped,
/// and everything about the query goes to stderr (#2137).
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class FetchOutputTests
{
    [Fact]
    public async Task ATable_IsAllThatGoesToStdout()
    {
        var (exit, stdout, stderr) = await RunAsync(new QueryResult
        {
            EntityLogicalName = "account",
            Columns = [new QueryColumn { LogicalName = "name" }],
            Records = [new Dictionary<string, QueryValue> { ["name"] = QueryValue.Simple("Contoso") }],
            Count = 1,
            TotalCount = 7,
            MoreRecords = true,
            PagingCookie = "<cookie page='1'/>",
            ExecutionTimeMs = 12
        });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(["name", new string('-', 20), "Contoso"], Lines(stdout));
        foreach (var status in new[]
                 {
                     "Entity: account", "Records: 1", "Total Count: 7", "More records available", "Execution Time: 12ms",
                     "Paging cookie (for continuation):", "<cookie page='1'/>"
                 })
        {
            Assert.Contains(status, stderr);
        }
    }

    [Fact]
    public async Task NoRecords_WritesNothingToStdout()
    {
        var (exit, stdout, stderr) = await RunAsync(new QueryResult { EntityLogicalName = "account", Columns = [], Records = [], Count = 0 });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("", stdout);
        Assert.Contains("No records found.", stderr);
    }

    /// <summary>A joined table's column was shown as the main table's column of that name, or as empty (#2456).</summary>
    [Theory]
    [InlineData("Text", "name                 | c.name               | c.jobtitle", "Contoso              | Anna                 | Buyer")]
    [InlineData("Csv", "name,c.name,c.jobtitle", "Contoso,Anna,Buyer")]
    public async Task AJoinedTablesColumn_HasItsOwnHeadingAndValue(string format, string heading, string row)
    {
        var (exit, stdout, _) = await RunAsync(new QueryResult
        {
            EntityLogicalName = "account",
            Columns =
            [
                new QueryColumn { LogicalName = "name" },
                new QueryColumn { LogicalName = "name", LinkedEntityAlias = "c" },
                new QueryColumn { LogicalName = "jobtitle", LinkedEntityAlias = "c" }
            ],
            Records =
            [
                new Dictionary<string, QueryValue>
                {
                    ["name"] = QueryValue.Simple("Contoso"), ["c.name"] = QueryValue.Simple("Anna"), ["c.jobtitle"] = QueryValue.Simple("Buyer")
                }
            ],
            Count = 1
        }, "--output-format", format);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal((heading, row), (Lines(stdout)[0], Lines(stdout)[^1]));
    }

    private static string[] Lines(string text) =>
        text.TrimEnd('\r', '\n').Split('\n').Select(line => line.TrimEnd()).ToArray();

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(QueryResult result, params string[] options)
    {
        var executor = new Mock<IQueryExecutor>();
        executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        var command = FetchCommand.Create(_ => Task.FromResult(new ServiceCollection()
            .AddSingleton(executor.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "test" }, EnvironmentUrl = "https://example.invalid" })
            .BuildServiceProvider()));

        var (originalOut, originalError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await command.Parse(["<fetch><entity name='account'/></fetch>", .. options]).InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
