using System.CommandLine;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.WebResources;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.WebResources;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.WebResources;

/// <summary>
/// #2515: 'webresources list' and 'webresources url' say that Dataverse could not be reached. Any other failure keeps
/// the code, the exit code and the message it had.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ListAndUrlUnreachableTests
{
    private const string Listing = "list";
    private const string ListingOfSolution = "list --solution new_core";
    private const string Url = "url new_/scripts/app.js";

    public static TheoryData<string, string, string> Unreachable
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var kind in new[]
                     {
                         "connection: pool could not connect", "connection: no token, network error hidden",
                         "connection: sign-in service not reached", "connection: HTTP request failed",
                     })
            {
                data.Add(Listing, kind, "the list of web resources");
                data.Add(ListingOfSolution, kind, "the solution");
                data.Add(Url, kind, "the list of web resources");
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Unreachable))]
    public async Task WithoutAConnection_SaysThatDataverseCouldNotBeReached(string command, string kind, string what)
    {
        var (exit, code, message) = await RunAsync(command, WebResourceContentReadFailureTests.Make(kind));

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.Connection.Failed, code);
        Assert.StartsWith($"Could not reach Dataverse, so {what} could not be read.", message);
    }

    public static TheoryData<string, string> OtherFailures
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var command in new[] { Listing, ListingOfSolution, Url })
            {
                data.Add(command, "other Dataverse fault");
                data.Add(command, "missing privilege (PrivilegeDenied fault)");
                data.Add(command, "sign-in refused (no token)");
                data.Add(command, "timeout");
                data.Add(command, "HTTP 400");
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task AnyOtherFailure_IsReportedUnchanged(string command, string kind)
    {
        var failure = kind == "HTTP 400"
            ? new HttpRequestException("Bad request", null, HttpStatusCode.BadRequest)
            : WebResourceContentReadFailureTests.Make(kind);

        var (exit, code, message) = await RunAsync(command, failure);

        var expected = ExceptionMapper.Map(failure);
        Assert.NotEqual(ErrorCodes.Connection.Failed, code);
        Assert.Equal(ExceptionMapper.ToExitCode(failure), exit);
        Assert.Equal(expected.Code, code);
        Assert.Equal(expected.Message, message);
    }

    /// <summary>Runs the command with services whose first read fails.</summary>
    private static async Task<(int Exit, string? Code, string? Message)> RunAsync(string command, Exception failure)
    {
        var webResources = new Mock<IWebResourceService>(MockBehavior.Strict);
        webResources.Setup(s => s.ListAsync(It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var solutions = new Mock<ISolutionService>(MockBehavior.Strict);
        solutions.Setup(s => s.GetAsync("new_core", It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        Task<ServiceProvider> Connect(CancellationToken _) => Task.FromResult(new ServiceCollection()
            .AddSingleton(webResources.Object)
            .AddSingleton(solutions.Object)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());

        var parsed = WebResourcesCommandGroup.Create().Parse($"{command} --output-format json");
        Assert.Empty(parsed.Errors);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        ListCommand.ConnectOverride.Value = Connect;
        UrlCommand.ConnectOverride.Value = Connect;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await parsed.InvokeAsync();
            using var json = JsonDocument.Parse(stdout.ToString());
            var error = json.RootElement.GetProperty("error");
            return (exit, error.GetProperty("code").GetString(), error.GetProperty("message").GetString());
        }
        finally
        {
            ListCommand.ConnectOverride.Value = null;
            UrlCommand.ConnectOverride.Value = null;
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }
}
