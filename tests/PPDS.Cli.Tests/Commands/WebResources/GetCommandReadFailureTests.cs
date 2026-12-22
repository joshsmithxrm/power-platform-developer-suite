using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.WebResources;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.Services.WebResources;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;
using Xunit;
using WebResourceInfo = PPDS.Cli.Services.WebResources.WebResourceInfo;

namespace PPDS.Cli.Tests.Commands.WebResources;

/// <summary>
/// #2010: 'ppds webresources get &lt;name&gt; --unpublished', run through the real root command against the real
/// <see cref="WebResourceService"/> over a fake pooled client, reports a failed read with its own error code and exit
/// code; only Dataverse's "does not exist" answer is WebResource.NotFound.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class GetCommandReadFailureTests : IClassFixture<GetCommandReadFailureTests.RootCommandFixture>
{
    /// <summary>
    /// One real root command for this class only. Building it via <c>Program.CreateRootCommand</c> per invocation made
    /// the expanded matrix slow; each test still parses a fresh <see cref="ParseResult"/> and invokes it end to end.
    /// The class is non-parallel (console-capture collection), so the root is never parsed concurrently.
    /// </summary>
    public sealed class RootCommandFixture
    {
        private readonly Lazy<Command> _root =
            new(() => PPDS.Cli.Program.CreateRootCommand(includeInternal: true), LazyThreadSafetyMode.ExecutionAndPublication);

        public Command Root => _root.Value;
    }

    private readonly RootCommandFixture _fixture;

    public GetCommandReadFailureTests(RootCommandFixture fixture) => _fixture = fixture;

    private const string Name = "new_/scripts/app.js";
    private static readonly Guid Id = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static TheoryData<string, string, int> Outcomes
    {
        get => AddTypedStatusOnly(RealisticOutcomes);
    }

    /// <summary>
    /// #2084 regression: pooled 401/403 whose inner and outer text is neutral or names the opposite status, so only
    /// the typed status decides the code and exit 5.
    /// </summary>
    public static TheoryData<string, string, int> TypedStatusOnlyOutcomes
    {
        get => AddTypedStatusOnly(new TheoryData<string, string, int>());
    }

    private static TheoryData<string, string, int> AddTypedStatusOnly(TheoryData<string, string, int> data)
    {
        foreach (var k in WebResourceContentReadFailureTests.TypedStatusOnlyKinds)
        {
            data.Add(k.Kind,
                k.Status == System.Net.HttpStatusCode.Unauthorized ? ErrorCodes.Auth.Expired : ErrorCodes.Auth.InsufficientPermissions,
                ExitCodes.AuthError);
        }
        return data;
    }

    private static TheoryData<string, string, int> RealisticOutcomes => new()
    {
        { "throttled: number of requests", ErrorCodes.Connection.Throttled, ExitCodes.ConnectionError },
        { "throttled: pool gave up waiting", ErrorCodes.Connection.Throttled, ExitCodes.ConnectionError },
        { "throttled: HTTP 429", ErrorCodes.Connection.Throttled, ExitCodes.ConnectionError },
        { "HTTP 401", ErrorCodes.Auth.Expired, ExitCodes.AuthError },
        { "HTTP 403", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError },
        { "missing privilege (PrivilegeDenied fault)", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError },
        { "missing privilege (pooled client)", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError },
        { "sign-in expired (raw fault)", ErrorCodes.Auth.Expired, ExitCodes.AuthError },
        { "sign-in expired (pooled client)", ErrorCodes.Auth.Expired, ExitCodes.AuthError },
        { "connection: HTTP request failed", ErrorCodes.Connection.Failed, ExitCodes.ConnectionError },
        { "connection: pool could not connect", ErrorCodes.Connection.Failed, ExitCodes.ConnectionError },
        { "timeout", ErrorCodes.Connection.Timeout, ExitCodes.ConnectionError },
        { "timeout: HTTP request cancelled by its own timer", ErrorCodes.Connection.Timeout, ExitCodes.ConnectionError },
        { "other Dataverse fault", ErrorCodes.External.ServiceUnavailable, ExitCodes.ConnectionError },
        // #2084: the real pool wraps HTTP 401/403 in DataverseConnectionException; the typed status decides (exit 5).
        { "HTTP 401 (pool wrapper, neutral message)", ErrorCodes.Auth.Expired, ExitCodes.AuthError },
        { "HTTP 401 (pool wrapper, connection wording)", ErrorCodes.Auth.Expired, ExitCodes.AuthError },
        { "HTTP 401 (pool wrapper, credentials wording)", ErrorCodes.Auth.Expired, ExitCodes.AuthError },
        { "HTTP 403 (pool wrapper, neutral message)", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError },
        { "HTTP 403 (pool wrapper, connection wording)", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError },
        { "HTTP 403 (pool wrapper, credentials wording)", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError },
        // Controls: other statuses in the same wrapper, and 401 outside it, keep their meaning.
        { "throttled: HTTP 429 (pool wrapper)", ErrorCodes.Connection.Throttled, ExitCodes.ConnectionError },
        { "connection: pool wrapper, HTTP 500", ErrorCodes.Connection.Failed, ExitCodes.ConnectionError },
        { "connection: pool wrapper, HTTP 500, connection wording", ErrorCodes.Connection.Failed, ExitCodes.ConnectionError },
        { "timeout wrapping HTTP 401", ErrorCodes.Connection.Timeout, ExitCodes.ConnectionError },
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task GetUnpublished_ReadFailure_ReportsItsOwnCodeAndExitCode(string kind, string expectedCode, int expectedExit)
    {
        var client = ClientWithOneResource();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.Make(kind));

        var (exit, stdout, _) = await RunAsync(client, $"webresources get {Name} --unpublished --output-format json");

        Assert.Equal(expectedExit, exit);
        Assert.NotEqual(ExitCodes.NotFoundError, exit);
        Assert.Equal(expectedCode, ErrorCode(stdout));
    }

    [Fact]
    public async Task GetUnpublished_IncompleteReply_ReportsAServiceError()
    {
        var client = ClientWithOneResource();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveUnpublishedResponse());

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: true));

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ErrorCode(stdout));
    }

    [Fact]
    public async Task GetUnpublished_TimeoutWithInnerFault_ReportsTimeout()
    {
        var client = ClientWithOneResource();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Read timed out", WebResourceContentReadFailureTests.DoesNotExist()));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: true));

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.Connection.Timeout, ErrorCode(stdout));
    }

    [Theory]
    [InlineData("timeout", ErrorCodes.Connection.Timeout, ExitCodes.ConnectionError)]
    [InlineData("throttled: number of requests", ErrorCodes.Connection.Throttled, ExitCodes.ConnectionError)]
    [InlineData("other Dataverse fault", ErrorCodes.External.ServiceUnavailable, ExitCodes.ConnectionError)]
    [InlineData("HTTP 401 (pool wrapper, neutral message)", ErrorCodes.Auth.Expired, ExitCodes.AuthError)]
    [InlineData("HTTP 403 (pool wrapper, credentials wording)", ErrorCodes.Auth.InsufficientPermissions, ExitCodes.AuthError)]
    [MemberData(nameof(TypedStatusOnlyOutcomes))]
    public async Task Get_LookupFailureThroughAnSdkWrapper_ReportsTheCause(string kind, string code, int expected)
    {
        var cause = WebResourceContentReadFailureTests.Make(kind);
        var client = ClientWithLookup(() => Task.FromException<EntityCollection>(
            new InvalidOperationException("The request failed.", new Exception("wrapper", cause))));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false));

        Assert.Equal(expected, exit);
        Assert.Equal(code, ErrorCode(stdout));
        VerifyOnlyTheLookupRan(client);
    }

    [Fact]
    public async Task GetUnpublished_DoesNotExist_IsWebResourceNotFound()
    {
        var client = ClientWithOneResource();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(WebResourceContentReadFailureTests.DoesNotExist());

        var (exit, stdout, _) = await RunAsync(client, $"webresources get {Name} --unpublished --output-format json");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Equal(ErrorCodes.WebResource.NotFound, ErrorCode(stdout));
    }

    [Fact]
    public async Task GetUnpublished_Success_WritesTheDraft()
    {
        var client = ClientWithOneResource();
        var draft = new Entity(WebResource.EntityLogicalName, Id)
        {
            [WebResource.Fields.Content] = Convert.ToBase64String("draft();"u8.ToArray()),
            [WebResource.Fields.Name] = Name,
            [WebResource.Fields.WebResourceType] = new OptionSetValue(3),
        };
        var response = new RetrieveUnpublishedResponse();
        response.Results["Entity"] = draft;
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(response);

        var (exit, stdout, _) = await RunAsync(client, $"webresources get {Name} --unpublished --output-format json");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("draft();", stdout);
    }

    [Fact]
    public async Task GetPublished_ReadFailure_ReportsItsOwnCode()
    {
        // The name lookup succeeds; the published content query (TopCount 1) is throttled.
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => ((QueryExpression)q).TopCount == 1
                ? Task.FromException<EntityCollection>(WebResourceContentReadFailureTests.Make("throttled: number of requests"))
                : Task.FromResult(new EntityCollection([Row()])));

        var (exit, stdout, _) = await RunAsync(client, $"webresources get {Name} --output-format json");

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.Connection.Throttled, ErrorCode(stdout));
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public Task GetPublished_ByName_LookupFailure_ReportsItsOwnCodeAndExitCode(string kind, string expectedCode, int expectedExit)
        => AssertLookupFailureAsync(Name, unpublished: false, kind, expectedCode, expectedExit);

    [Theory]
    [MemberData(nameof(Outcomes))]
    public Task GetPublished_ById_LookupFailure_ReportsItsOwnCodeAndExitCode(string kind, string expectedCode, int expectedExit)
        => AssertLookupFailureAsync(Id.ToString(), unpublished: false, kind, expectedCode, expectedExit);

    [Theory]
    [MemberData(nameof(Outcomes))]
    public Task GetUnpublished_ByName_LookupFailure_ReportsItsOwnCodeAndExitCode(string kind, string expectedCode, int expectedExit)
        => AssertLookupFailureAsync(Name, unpublished: true, kind, expectedCode, expectedExit);

    [Theory]
    [MemberData(nameof(Outcomes))]
    public Task GetUnpublished_ById_LookupFailure_ReportsItsOwnCodeAndExitCode(string kind, string expectedCode, int expectedExit)
        => AssertLookupFailureAsync(Id.ToString(), unpublished: true, kind, expectedCode, expectedExit);

    [Fact]
    public async Task Get_LookupCancelledByTheCaller_StaysACancellation()
    {
        using var cts = new CancellationTokenSource();
        var cancellation = new OperationCanceledException(cts.Token);
        var client = ClientWithLookup(() =>
        {
            cts.Cancel();
            return Task.FromException<EntityCollection>(cancellation);
        });

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false), cts.Token);

        AssertReportedUnchanged(cancellation, exit, stdout);
        VerifyOnlyTheLookupRan(client);
    }

    [Fact]
    public async Task Get_LookupFailureThatIsNotADataverseFailure_IsReportedUnchanged()
    {
        var failure = new InvalidCastException("unexpected response type");
        var client = ClientWithLookup(() => Task.FromException<EntityCollection>(failure));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false));

        AssertReportedUnchanged(failure, exit, stdout);
        VerifyOnlyTheLookupRan(client);
    }

    [Fact]
    public async Task Get_LookupFailureThatAlreadyHasACode_KeepsThatCode()
    {
        var failure = new PpdsException(ErrorCodes.WebResource.NotEditable, "Already coded.", new InvalidOperationException("inner"));
        var client = ClientWithLookup(() => Task.FromException<EntityCollection>(failure));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false));

        Assert.Equal(ErrorCodes.WebResource.NotEditable, ErrorCode(stdout));
        AssertReportedUnchanged(failure, exit, stdout);
        VerifyOnlyTheLookupRan(client);
    }

    [Theory]
    [InlineData(Name, false)]
    [InlineData(Name, true)]
    [InlineData("44444444-4444-4444-4444-444444444444", false)]
    [InlineData("44444444-4444-4444-4444-444444444444", true)]
    public async Task Get_LookupSucceedsWithNoRows_IsWebResourceNotFound(string target, bool unpublished)
    {
        var client = ClientWithLookup(() => Task.FromResult(new EntityCollection()));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(target, unpublished));

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Equal(ErrorCodes.WebResource.NotFound, ErrorCode(stdout));
        VerifyOnlyTheLookupRan(client);
    }

    [Fact]
    public async Task Get_LookupMatchesSeveralResources_IsAmbiguous()
    {
        var other = Row();
        other.Id = Guid.Parse("55555555-5555-5555-5555-555555555555");
        other[WebResource.Fields.Name] = "new_/forms/app.js";
        var client = ClientWithLookup(() => Task.FromResult(new EntityCollection([Row(), other])));

        var (exit, stdout, _) = await RunAsync(client, CommandLine("app.js", unpublished: false));

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal(ErrorCodes.WebResource.Ambiguous, ErrorCode(stdout));
        VerifyOnlyTheLookupRan(client);
    }

    // ---- #2084: an existing text resource whose content does not come back is a service failure (exit 2) ----

    public static TheoryData<string> ContentlessDraftReplies => new()
    {
        "row without content",
        "null reply",
        "entity-less reply",
        "wrong reply type",
    };

    [Theory]
    [MemberData(nameof(ContentlessDraftReplies))]
    public async Task GetUnpublished_ReplyWithoutTheText_IsAServiceFailure_NotNotFoundOrEmpty(string kind)
    {
        var client = ClientWithOneResource();
        OrganizationResponse? reply = kind switch
        {
            "row without content" => WebResourceContentReadFailureTests.DraftReply(ContentRow(null)),
            "null reply" => null,
            "entity-less reply" => new RetrieveUnpublishedResponse(),
            "wrong reply type" => new OrganizationResponse(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(reply!);

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: true));

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ErrorCode(stdout));
    }

    [Fact]
    public async Task GetPublished_RowWithoutContent_IsAServiceFailure()
    {
        // The lookup and the published content query both return the row; the content column is missing.
        var client = ClientWithOneResource();

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false));

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ErrorCode(stdout));
    }

    [Fact]
    public async Task GetPublished_NullReply_IsAServiceFailure()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Task.FromResult(((QueryExpression)q).TopCount == 1
                ? null!
                : new EntityCollection([Row()])));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false));

        Assert.Equal(ExitCodes.ConnectionError, exit);
        Assert.Equal(ErrorCodes.External.ServiceUnavailable, ErrorCode(stdout));
    }

    [Fact]
    public async Task GetPublished_ContentQueryFindsNoRow_IsWebResourceNotFound()
    {
        // Deleted between the lookup and the read: published zero rows remains not found (exit 6).
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Task.FromResult(((QueryExpression)q).TopCount == 1
                ? new EntityCollection()
                : new EntityCollection([Row()])));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished: false));

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Equal(ErrorCodes.WebResource.NotFound, ErrorCode(stdout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_EmptyText_Succeeds_WithEmptyContent(bool unpublished)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Task.FromResult(new EntityCollection(
                [((QueryExpression)q).TopCount == 1 ? ContentRow("") : Row()])));
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebResourceContentReadFailureTests.DraftReply(ContentRow("")));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(Name, unpublished));

        Assert.Equal(ExitCodes.Success, exit);
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal(string.Empty, FindContent(json.RootElement));
    }

    /// <summary>
    /// GetCommand itself tells an absent resource (null result, exit 6) from a resource returned without content
    /// (exit 4), whichever <see cref="IWebResourceService"/> implementation answers.
    /// </summary>
    [Theory]
    [InlineData("absent", ExitCodes.NotFoundError, ErrorCodes.WebResource.NotFound)]
    [InlineData("null content", ExitCodes.ConnectionError, ErrorCodes.External.ServiceUnavailable)]
    [InlineData("null content, binary type in the reply", ExitCodes.ConnectionError, ErrorCodes.External.ServiceUnavailable)]
    public async Task Get_AlternateProvider_DistinguishesAbsentFromNullContent(string reply, int expectedExit, string expectedCode)
    {
        var service = AlternateProvider(reply switch
        {
            "absent" => null,
            "null content" => new WebResourceContent(Id, Name, 3, null, null),
            _ => new WebResourceContent(Id, Name, 5, null, null),
        });

        var (exit, stdout, _) = await RunAsync(service.Object, CommandLine(Name, unpublished: true).Split(' '));

        Assert.Equal(expectedExit, exit);
        Assert.Equal(expectedCode, ErrorCode(stdout));
    }

    [Fact]
    public async Task Get_AlternateProvider_EmptyText_Succeeds()
    {
        var service = AlternateProvider(new WebResourceContent(Id, Name, 3, string.Empty, null));

        var (exit, stdout, _) = await RunAsync(service.Object, CommandLine(Name, unpublished: false).Split(' '));

        Assert.Equal(ExitCodes.Success, exit);
        using var json = JsonDocument.Parse(stdout);
        Assert.Equal(string.Empty, FindContent(json.RootElement));
    }

    [Theory]
    [InlineData("null content", ExitCodes.ConnectionError)]
    [InlineData("absent", ExitCodes.NotFoundError)]
    [InlineData("read failure", ExitCodes.ConnectionError)]
    public async Task GetToOutputFile_FailedOrMissingRead_DoesNotOverwriteTheFile(string reply, int expectedExit)
    {
        var path = Path.Combine(Path.GetTempPath(), "ppds-2084-get-" + Guid.NewGuid().ToString("N") + ".js");
        await File.WriteAllTextAsync(path, "keep();");
        try
        {
            var service = AlternateProvider(reply == "null content" ? new WebResourceContent(Id, Name, 3, null, null) : null);
            if (reply == "read failure")
            {
                service.Setup(s => s.GetContentAsync(Id, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new PpdsException(ErrorCodes.Connection.Timeout, "Reading timed out."));
            }

            var (exit, _, _) = await RunAsync(service.Object, ["webresources", "get", Name, "--unpublished", "--output", path]);

            Assert.Equal(expectedExit, exit);
            Assert.Equal("keep();", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GetToOutputFile_EmptyText_WritesAnEmptyFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "ppds-2084-get-" + Guid.NewGuid().ToString("N") + ".js");
        await File.WriteAllTextAsync(path, "old();");
        try
        {
            var service = AlternateProvider(new WebResourceContent(Id, Name, 3, string.Empty, null));

            var (exit, _, _) = await RunAsync(service.Object, ["webresources", "get", Name, "--output", path]);

            Assert.Equal(ExitCodes.Success, exit);
            Assert.Equal(string.Empty, await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Mock<IWebResourceService> AlternateProvider(WebResourceContent? content)
    {
        var service = new Mock<IWebResourceService>(MockBehavior.Strict);
        service.Setup(s => s.ListAsync(It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListResult<WebResourceInfo>
            {
                Items = [new WebResourceInfo(Id, Name, null, 3, false, null, null, null, null)],
                TotalCount = 1,
                FiltersApplied = []
            });
        service.Setup(s => s.GetContentAsync(Id, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);
        return service;
    }

    private static Entity ContentRow(string? content)
        => WebResourceContentReadFailureTests.TextRow(content, type: 3, id: Id);

    /// <summary>The <c>content</c> value of a successful JSON output, wherever the writer nests the payload.</summary>
    private static string? FindContent(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            return content.GetString();
        foreach (var property in element.EnumerateObject())
        {
            if (FindContent(property.Value) is { } nested) return nested;
        }
        return null;
    }

    private async Task AssertLookupFailureAsync(
        string target, bool unpublished, string kind, string expectedCode, int expectedExit)
    {
        var client = ClientWithLookup(() =>
            Task.FromException<EntityCollection>(WebResourceContentReadFailureTests.Make(kind)));

        var (exit, stdout, _) = await RunAsync(client, CommandLine(target, unpublished));

        Assert.Equal(expectedExit, exit);
        Assert.NotEqual(ExitCodes.NotFoundError, exit);
        Assert.Equal(expectedCode, ErrorCode(stdout));
        VerifyOnlyTheLookupRan(client);
    }

    private static void AssertReportedUnchanged(Exception failure, int exit, string stdout)
    {
        Assert.Equal(ExceptionMapper.ToExitCode(failure), exit);
        Assert.Equal(ExceptionMapper.Map(failure, context: "getting web resource", debug: false).Code, ErrorCode(stdout));
    }

    /// <summary>One lookup query was sent, and neither the published nor the unpublished content was read.</summary>
    private static void VerifyOnlyTheLookupRan(Mock<IPooledClient> client)
    {
        client.Verify(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static string CommandLine(string target, bool unpublished)
        => $"webresources get {target}{(unpublished ? " --unpublished" : string.Empty)} --output-format json";

    private static Mock<IPooledClient> ClientWithLookup(Func<Task<EntityCollection>> lookup)
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns(lookup);
        return client;
    }

    private static Mock<IPooledClient> ClientWithOneResource()
    {
        var client = new Mock<IPooledClient>(MockBehavior.Loose);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([Row()]));
        return client;
    }

    private static Entity Row() => new(WebResource.EntityLogicalName, Id)
    {
        [WebResource.Fields.Name] = Name,
        [WebResource.Fields.WebResourceType] = new OptionSetValue(3),
        [WebResource.Fields.IsManaged] = false,
    };

    private static string? ErrorCode(string stdout)
    {
        using var json = JsonDocument.Parse(stdout);
        return json.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        Mock<IPooledClient> client, string commandLine, CancellationToken cancellationToken = default)
        => RunAsync(RealService(client), commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries), cancellationToken);

    private static IWebResourceService RealService(Mock<IPooledClient> client)
    {
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new WebResourceService(pool.Object, new Mock<ISolutionService>().Object,
            new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance);
    }

    /// <summary>Runs the real root command against any <see cref="IWebResourceService"/>, including an alternate provider.</summary>
    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        IWebResourceService service, string[] args, CancellationToken cancellationToken = default)
    {
        var parsed = _fixture.Root.Parse(args);
        Assert.Empty(parsed.Errors);
        Assert.Equal("get", parsed.CommandResult.Command.Name);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        GetCommand.ConnectOverride.Value = _ => Task.FromResult(new ServiceCollection()
            .AddSingleton<IWebResourceService>(service)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await parsed.InvokeAsync(cancellationToken: cancellationToken);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            GetCommand.ConnectOverride.Value = null;
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }
}
