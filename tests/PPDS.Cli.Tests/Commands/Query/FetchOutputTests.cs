using System.CommandLine;
using System.ServiceModel;
using System.Text.Json.Nodes;
using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Moq;
using Moq.Language.Flow;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Query;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Resilience;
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

    /// <summary>A cookie alone was sent as page 1, and Dataverse returned the first page again without a word.</summary>
    [Fact]
    public async Task APagingCookieWithoutAPage_IsRefusedBeforeAnythingIsSent()
    {
        var (exit, stdout, stderr) = await RunAsync(
            executor => executor.ThrowsAsync(new InvalidOperationException("the query was sent")), "--paging-cookie", "<cookie page='1'/>");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("", stdout);
        Assert.Contains("--paging-cookie needs --page", stderr);
        Assert.DoesNotContain("the query was sent", stderr);
    }

    [Fact]
    public async Task APagingCookieWithItsPage_IsSent()
    {
        var (exit, _, _) = await RunAsync(
            new QueryResult { EntityLogicalName = "account", Columns = [], Records = [], Count = 0 }, "--paging-cookie", "<cookie page='1'/>", "--page", "2");

        Assert.Equal(ExitCodes.Success, exit);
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

    public static TheoryData<Exception, string, string, int> Failures() => new()
    {
        { new XmlException("The 'x' start tag does not match"), ErrorCodes.Query.InvalidFetchXml, "Invalid FetchXML: The 'x' start tag does not match", ExitCodes.InvalidArguments },
        { new ArgumentException("Invalid FetchXML: missing entity element", "fetchXml"), ErrorCodes.Query.InvalidFetchXml, "Invalid FetchXML: missing entity element", ExitCodes.InvalidArguments },
        { Fault("No column 'x'. orgIndex: 2, id: 7d1a2b3c-0000-4000-8000-00000000abcd"), ErrorCodes.Query.ExecutionFailed, "Dataverse refused the request: No column 'x'. orgIndex: 2, id: (id)", ExitCodes.Failure },
        // These have a code of their own, and what to do depends on it.
        { new ServiceProtectionException("one", TimeSpan.Zero, 1, Fault("Slow down")), ErrorCodes.Connection.Throttled, "Service protection limit hit for connection 'one'. Retry after 00:00:00.", ExitCodes.ConnectionError },
        { new IOException("The connection was closed", new System.Net.Sockets.SocketException()), ErrorCodes.Connection.Failed, "The connection was closed", ExitCodes.ConnectionError },
        { new InvalidOperationException("A defect"), ErrorCodes.Operation.Internal, "A defect", ExitCodes.Failure },
    };

    /// <summary>An agent can correct its query only if it is told that the query is wrong.</summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailure_HasTheCodeThatTheDaemonAndTheMcpServerGive(Exception failure, string code, string message, int exitCode)
    {
        var (exit, stdout, _) = await RunAsync(executor => executor.ThrowsAsync(failure), "--output-format", "Json");

        var error = JsonNode.Parse(stdout)!["error"]!;
        Assert.Equal((code, message, exitCode), (error["code"]!.GetValue<string>(), error["message"]!.GetValue<string>(), exit));
    }

    private static FaultException<OrganizationServiceFault> Fault(string message)
        => new(new OrganizationServiceFault { ErrorCode = 1, Message = message }, new FaultReason(message));

    private static string[] Lines(string text) =>
        text.TrimEnd('\r', '\n').Split('\n').Select(line => line.TrimEnd()).ToArray();

    private static Task<(int Exit, string Stdout, string Stderr)> RunAsync(QueryResult result, params string[] options)
        => RunAsync(executor => executor.ReturnsAsync(result), options);

    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(Action<ISetup<IQueryExecutor, Task<QueryResult>>> answer, params string[] options)
    {
        var executor = new Mock<IQueryExecutor>();
        answer(executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())));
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
