using System.Net.Http;
using System.Net.Sockets;
using System.ServiceModel;
using System.ServiceModel.Security;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Services.WebResources;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;
using Xunit;

namespace PPDS.Cli.Tests.Services.WebResources;

/// <summary>
/// #2010: reading a web resource's content returns null only when Dataverse says the record does not exist; every
/// other failure reaches the caller as a <see cref="PpdsException"/> whose code says what happened, and a cancellation
/// the caller asked for stays a cancellation. Runs the real <see cref="WebResourceService"/> over a fake pooled client.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WebResourceContentReadFailureTests
{
    private static readonly Guid Id = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly Mock<IDataverseConnectionPool> _pool = new(MockBehavior.Strict);
    private readonly Mock<IPooledClient> _client = new(MockBehavior.Loose);

    public WebResourceContentReadFailureTests()
    {
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
    }

    private WebResourceService CreateService() =>
        new(_pool.Object, new Mock<ISolutionService>().Object, new InactiveFakeShakedownGuard(), NullLogger<WebResourceService>.Instance);

    internal static FaultException<OrganizationServiceFault> Fault(int code, string message) =>
        new(new OrganizationServiceFault { ErrorCode = code, Message = message }, message);

    /// <summary>The "does not exist" fault a retrieve of an unknown id returns (ObjectDoesNotExist, 0x80040217).</summary>
    internal static FaultException<OrganizationServiceFault> DoesNotExist() =>
        Fault(unchecked((int)0x80040217), $"webresource With Id = {Id} Does Not Exist");

    /// <summary>Each failure kind the read can meet, with the code it must be reported as.</summary>
    public static TheoryData<string, string> FailureKinds => new()
    {
        { "throttled: number of requests", ErrorCodes.Connection.Throttled },
        { "throttled: execution time", ErrorCodes.Connection.Throttled },
        { "throttled: concurrent requests", ErrorCodes.Connection.Throttled },
        { "throttled: pool gave up waiting", ErrorCodes.Connection.Throttled },
        { "throttled: HTTP 429", ErrorCodes.Connection.Throttled },
        { "HTTP 401", ErrorCodes.Auth.Expired },
        { "HTTP 403", ErrorCodes.Auth.InsufficientPermissions },
        { "missing privilege (PrivilegeDenied fault)", ErrorCodes.Auth.InsufficientPermissions },
        { "missing privilege (pooled client)", ErrorCodes.Auth.InsufficientPermissions },
        { "missing privilege (raw fault)", ErrorCodes.Auth.InsufficientPermissions },
        { "sign-in expired (pooled client)", ErrorCodes.Auth.Expired },
        { "sign-in expired (token not sent)", ErrorCodes.Auth.Expired },
        { "connection: HTTP request failed", ErrorCodes.Connection.Failed },
        { "connection: socket", ErrorCodes.Connection.Failed },
        { "connection: pool could not connect", ErrorCodes.Connection.Failed },
        { "connection: WCF channel", ErrorCodes.Connection.Failed },
        { "timeout", ErrorCodes.Connection.Timeout },
        { "timeout: HTTP request cancelled by its own timer", ErrorCodes.Connection.Timeout },
        { "other Dataverse fault", ErrorCodes.External.ServiceUnavailable },
    };

    internal static Exception Make(string kind) => kind switch
    {
        "throttled: number of requests" => Fault(ServiceProtectionException.ErrorCodeRequestsExceeded, "Number of requests exceeded the limit"),
        "throttled: execution time" => Fault(ServiceProtectionException.ErrorCodeExecutionTimeExceeded, "Combined execution time exceeded"),
        "throttled: concurrent requests" => Fault(ServiceProtectionException.ErrorCodeConcurrentRequestsExceeded, "Concurrent requests exceeded"),
        "throttled: pool gave up waiting" => new ServiceProtectionException("All connections throttled."),
        "throttled: HTTP 429" => new HttpRequestException("Response status code does not indicate success: 429 (Too Many Requests).",
            null, System.Net.HttpStatusCode.TooManyRequests),
        "HTTP 401" => new HttpRequestException("Request failed.", null, System.Net.HttpStatusCode.Unauthorized),
        "HTTP 403" => new HttpRequestException("Access denied", null, System.Net.HttpStatusCode.Forbidden),
        // Dataverse's PrivilegeDenied (0x80040220); the shared authentication detector does not list it.
        "missing privilege (PrivilegeDenied fault)" => Fault(unchecked((int)0x80040220),
            "Principal user (Id=00000000-0000-0000-0000-000000000000, type=8) is missing prvReadWebResource privilege"),
        "missing privilege (pooled client)" => new DataverseAuthenticationException("You do not have permission.", requiresReauthentication: false),
        "missing privilege (raw fault)" => Fault(-2147180286, "Principal user is missing prvReadWebResource privilege"),
        "sign-in expired (pooled client)" => new DataverseAuthenticationException("Your session has expired.", requiresReauthentication: true),
        "sign-in expired (token not sent)" => new MessageSecurityException("The HTTP request is unauthorized with client authentication scheme 'Anonymous'."),
        "connection: HTTP request failed" => new HttpRequestException("No such host is known."),
        "connection: socket" => new SocketException((int)SocketError.ConnectionReset),
        "connection: pool could not connect" => new DataverseConnectionException("conn", "Could not connect", new HttpRequestException("refused")),
        "connection: WCF channel" => new CommunicationException("The underlying connection was closed."),
        "timeout" => new TimeoutException("The request channel timed out."),
        "timeout: HTTP request cancelled by its own timer" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException()),
        "other Dataverse fault" => Fault(-2147220891, "Generic SQL error."),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [MemberData(nameof(FailureKinds))]
    public async Task Unpublished_ReadFailure_IsThrownWithItsCode_NotReturnedAsNotFound(string kind, string expectedCode)
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Make(kind));

        var ex = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: false));

        Assert.Equal(expectedCode, ex.ErrorCode);
        Assert.Contains("unpublished content of the web resource", ex.UserMessage);
        Assert.DoesNotContain(Id.ToString(), ex.UserMessage);
        Assert.NotNull(ex.InnerException);
    }

    [Theory]
    [MemberData(nameof(FailureKinds))]
    public async Task Published_ReadFailure_IsThrownWithItsCode(string kind, string expectedCode)
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Make(kind));

        var ex = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: true));

        Assert.Equal(expectedCode, ex.ErrorCode);
        Assert.Contains("published content of the web resource", ex.UserMessage);
    }

    [Theory]
    [InlineData("throttled: pool gave up waiting", ErrorCodes.Connection.Throttled)]
    [InlineData("connection: pool could not connect", ErrorCodes.Connection.Failed)]
    [InlineData("timeout", ErrorCodes.Connection.Timeout)]
    public async Task Unpublished_FailureGettingAPooledClient_IsThrownWithItsCode(string kind, string expectedCode)
    {
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Make(kind));

        var ex = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: false));

        Assert.Equal(expectedCode, ex.ErrorCode);
    }

    [Fact]
    public async Task Unpublished_PrivilegeAndExpiry_AreAuthExceptions_WithTheReauthenticationFlag()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Make("sign-in expired (pooled client)"));
        var expired = await Assert.ThrowsAsync<PpdsAuthException>(() => CreateService().GetContentAsync(Id));
        Assert.True(expired.RequiresReauthentication);

        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Make("missing privilege (raw fault)"));
        var denied = await Assert.ThrowsAsync<PpdsAuthException>(() => CreateService().GetContentAsync(Id));
        Assert.False(denied.RequiresReauthentication);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientAcquisitionCannotEstablishAResourceIsMissing(bool published)
    {
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(DoesNotExist());

        var failure = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, failure.ErrorCode);
        Assert.Empty(_client.Invocations);
    }

    [Fact]
    public async Task ClientDisposalCannotReplaceASuccessfulReadWithNotFound()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([new Entity("webresource", Id)]));
        _client.Setup(c => c.DisposeAsync()).ThrowsAsync(DoesNotExist());

        var failure = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: true));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, failure.ErrorCode);
        _client.Verify(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationWithAnInnerFaultDoesNotMeanMissing(bool requested)
    {
        using var cts = new CancellationTokenSource();
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (requested) cts.Cancel();
                var failure = new OperationCanceledException("Read cancelled", DoesNotExist(), cts.Token);
                return Task.FromException<OrganizationResponse>(failure);
            });

        Task<WebResourceContent?> Read() => CreateService().GetContentAsync(Id, published: false, cts.Token);
        if (requested)
        {
            var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
            Assert.Equal(cts.Token, cancellation.CancellationToken);
        }
        else
        {
            var failure = await Assert.ThrowsAnyAsync<PpdsException>(Read);
            Assert.Equal(ErrorCodes.Connection.Timeout, failure.ErrorCode);
        }
    }

    [Fact]
    public async Task AlreadyClassifiedReadFailureIsPreservedEvenWhenItsCauseIsMissing()
    {
        var expected = new PpdsException(ErrorCodes.Connection.Failed, "Connection unavailable", DoesNotExist());
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expected);

        var actual = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetContentAsync(Id));

        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task SeveralFailuresCannotBeReducedToAMissingResource()
    {
        var failures = new AggregateException(DoesNotExist(), new TimeoutException());
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failures);

        var actual = await Assert.ThrowsAsync<AggregateException>(() => CreateService().GetContentAsync(Id));

        Assert.Same(failures, actual);
    }

    [Fact]
    public async Task WrappedCallerCancellationPreservesTheOriginalToken()
    {
        using var cts = new CancellationTokenSource();
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<OrganizationResponse>(
                    new InvalidOperationException("Read cancelled", new OperationCanceledException(cts.Token)));
            });

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().GetContentAsync(Id, cancellationToken: cts.Token));

        Assert.Equal(cts.Token, failure.CancellationToken);
    }

    [Fact]
    public async Task SingleWrappedMissingFaultIsStillRecognized()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AggregateException(new System.Reflection.TargetInvocationException(DoesNotExist())));

        Assert.Null(await CreateService().GetContentAsync(Id));
    }

    [Fact]
    public async Task Unpublished_DoesNotExistFault_IsTheOnlyFailureReturnedAsNull()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(DoesNotExist());

        var result = await CreateService().GetContentAsync(Id, published: false);

        Assert.Null(result);
    }

    [Fact]
    public async Task Unpublished_DoesNotExistFault_WrappedByTheSdk_IsStillNull()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The request failed.", new Exception("wrapper", DoesNotExist())));

        Assert.Null(await CreateService().GetContentAsync(Id, published: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unpublished_IncompleteReply_IsAServiceError(bool entityKeyPresent)
    {
        var response = new RetrieveUnpublishedResponse();
        if (entityKeyPresent) response.Results["Entity"] = null;
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: false));
        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.DoesNotContain(Id.ToString(), error.Message);
    }

    /// <summary>#2084: a draft reply that cannot be an answer about this resource is a service failure, never absence.</summary>
    public static TheoryData<string> MalformedDraftReplies => new()
    {
        "null response",
        "wrong response type",
        "entity key holds something else",
        "row for another id",
        "row for another table",
    };

    private static OrganizationResponse? MalformedDraft(string kind)
    {
        switch (kind)
        {
            case "null response":
                return null;
            case "wrong response type":
                var other = new OrganizationResponse();
                other.Results["Entity"] = TextRow("draft();");
                return other;
            case "entity key holds something else":
                var notAnEntity = new RetrieveUnpublishedResponse();
                notAnEntity.Results["Entity"] = "not an entity";
                return notAnEntity;
            case "row for another id":
                var otherRow = TextRow("draft();");
                otherRow.Id = Guid.Parse("99999999-9999-9999-9999-999999999999");
                return DraftReply(otherRow);
            case "row for another table":
                var account = TextRow("draft();");
                account.LogicalName = "account";
                return DraftReply(account);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [Theory]
    [MemberData(nameof(MalformedDraftReplies))]
    public async Task Unpublished_MalformedReply_IsAServiceError_NotNotFound(string kind)
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MalformedDraft(kind)!);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: false));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.Contains("unpublished content of the web resource", error.UserMessage);
        Assert.DoesNotContain(Id.ToString(), error.UserMessage);
    }

    [Fact]
    public async Task Unpublished_SendsRetrieveUnpublishedForTheRequestedResource()
    {
        OrganizationRequest? sent = null;
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((r, _) => sent = r)
            .ReturnsAsync(DraftReply(TextRow("draft();")));

        await CreateService().GetContentAsync(Id, published: false);

        var request = Assert.IsType<RetrieveUnpublishedRequest>(sent);
        Assert.Equal(WebResource.EntityLogicalName, request.Target.LogicalName);
        Assert.Equal(Id, request.Target.Id);
        Assert.Contains(WebResource.Fields.Content, request.ColumnSet.Columns);
    }

    [Fact]
    public async Task Published_NullReply_IsAServiceError_NotNotFound()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntityCollection)null!);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: true));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.Contains("published content of the web resource", error.UserMessage);
    }

    [Fact]
    public async Task Published_RowForAnotherId_IsAServiceError()
    {
        var other = TextRow("x();");
        other.Id = Guid.Parse("99999999-9999-9999-9999-999999999999");
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([other]));

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: true));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 3)]
    [InlineData(true, 11)]
    [InlineData(false, 11)]
    [InlineData(true, 0)] // the reply did not state a type: it is not assumed to be binary
    [InlineData(false, 0)]
    public async Task ExistingTextResourceWithoutContent_IsAServiceError_NeverAbsenceOrEmpty(bool published, int type)
    {
        var row = TextRow(null, type);
        if (type == 0) row.Attributes.Remove(WebResource.Fields.WebResourceType);
        SetUpReply(published, row);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.Contains("without its content", error.UserMessage);
        Assert.DoesNotContain(Id.ToString(), error.UserMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContentOfTheWrongKind_IsAServiceError(bool published)
    {
        var row = TextRow(null);
        row[WebResource.Fields.Content] = 42;
        SetUpReply(published, row);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyText_IsReturnedAsEmpty_NotAFailure(bool published)
    {
        SetUpReply(published, TextRow(""));

        var result = await CreateService().GetContentAsync(Id, published);

        Assert.NotNull(result);
        Assert.Equal(string.Empty, result.Content);
        Assert.Equal(3, result.WebResourceType);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 5)]
    [InlineData(true, 10)]
    [InlineData(false, 7)]
    public async Task BinaryResourceWithoutContent_KeepsItsMetadata(bool published, int type)
    {
        var row = TextRow(null, type);
        row[WebResource.Fields.Name] = "new_/logo.png";
        SetUpReply(published, row);

        var result = await CreateService().GetContentAsync(Id, published);

        Assert.NotNull(result);
        Assert.Equal(Id, result.Id);
        Assert.Equal("new_/logo.png", result.Name);
        Assert.Equal(type, result.WebResourceType);
        Assert.Null(result.Content);
    }

    private void SetUpReply(bool published, Entity row)
    {
        if (published)
        {
            _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EntityCollection([row]));
        }
        else
        {
            _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(DraftReply(row));
        }
    }

    /// <summary>A web resource row for <see cref="Id"/>; null content leaves the content column out of the reply.</summary>
    internal static Entity TextRow(string? content, int type = 3, Guid? id = null)
    {
        var row = new Entity(WebResource.EntityLogicalName, id ?? Id)
        {
            [WebResource.Fields.Name] = "new_/app.js",
            [WebResource.Fields.WebResourceType] = new OptionSetValue(type),
        };
        if (content is not null)
        {
            row[WebResource.Fields.Content] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content));
        }
        return row;
    }

    internal static RetrieveUnpublishedResponse DraftReply(Entity row)
    {
        var response = new RetrieveUnpublishedResponse();
        response.Results["Entity"] = row;
        return response;
    }

    [Theory]
    [InlineData("HTTP 401", true)]
    [InlineData("HTTP 403", false)]
    public async Task Unpublished_WrappedHttpStatus_DeterminesWhetherToSignInAgain(string kind, bool signIn)
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Read failed.", Make(kind)));

        var error = await Assert.ThrowsAsync<PpdsAuthException>(() => CreateService().GetContentAsync(Id));
        Assert.Equal(signIn, error.RequiresReauthentication);
    }

    [Fact]
    public async Task Published_NoRow_IsNull()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());

        Assert.Null(await CreateService().GetContentAsync(Id, published: true));
    }

    /// <summary>#2084: only the draft retrieve's missing-record fault means absence; a query answers absence with zero rows.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_DoesNotExistFault_IsAServiceError_NotAbsence(bool wrapped)
    {
        Exception fault = wrapped
            ? new InvalidOperationException("The request failed.", new Exception("wrapper", DoesNotExist()))
            : DoesNotExist();
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(fault);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetContentAsync(Id, published: true));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.Contains("published content of the web resource", error.UserMessage);
        Assert.DoesNotContain(Id.ToString(), error.UserMessage);
        Assert.NotNull(error.InnerException);
    }

    [Fact]
    public async Task Published_CancellationTheCallerAskedFor_WithAnInnerMissingFault_StaysACancellation()
    {
        using var cts = new CancellationTokenSource();
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<EntityCollection>(new OperationCanceledException("Read cancelled", DoesNotExist(), cts.Token));
            });

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().GetContentAsync(Id, published: true, cts.Token));

        Assert.Equal(cts.Token, cancellation.CancellationToken);
    }

    // ---- GetModifiedOnAsync, the conflict read of push and of the extension's save (#2084) ----

    private static readonly DateTime ServerModifiedOn = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>Replies to the modified-time query that are not an answer the conflict check can compare.</summary>
    public static TheoryData<string> IncompleteModifiedOnReplies => new()
    {
        "null collection",
        "row without modifiedon",
        "row with null modifiedon",
        "modifiedon of the wrong kind",
        "row for another id",
        "row for another table",
    };

    internal static EntityCollection? IncompleteModifiedOnReply(string kind, Guid id)
    {
        Entity Row() => new(WebResource.EntityLogicalName, id) { [WebResource.Fields.ModifiedOn] = ServerModifiedOn };
        switch (kind)
        {
            case "null collection":
                return null;
            case "row without modifiedon":
                return new EntityCollection([new Entity(WebResource.EntityLogicalName, id)]);
            case "row with null modifiedon":
                var nullModified = Row();
                nullModified[WebResource.Fields.ModifiedOn] = null;
                return new EntityCollection([nullModified]);
            case "modifiedon of the wrong kind":
                var text = Row();
                text[WebResource.Fields.ModifiedOn] = "2026-11-01T08:00:00Z";
                return new EntityCollection([text]);
            case "row for another id":
                var other = Row();
                other.Id = Guid.Parse("99999999-9999-9999-9999-999999999999");
                return new EntityCollection([other]);
            case "row for another table":
                var account = Row();
                account.LogicalName = "account";
                return new EntityCollection([account]);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [Theory]
    [MemberData(nameof(IncompleteModifiedOnReplies))]
    public async Task ModifiedOn_IncompleteReply_IsAServiceError_NotAbsenceOrATime(string kind)
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(IncompleteModifiedOnReply(kind, Id)!);

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetModifiedOnAsync(Id));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
        Assert.Contains("the modified time of the web resource", error.UserMessage);
        Assert.DoesNotContain(Id.ToString(), error.UserMessage);
    }

    [Fact]
    public async Task ModifiedOn_ZeroRows_IsNull()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());

        Assert.Null(await CreateService().GetModifiedOnAsync(Id));
    }

    [Fact]
    public async Task ModifiedOn_RowForThisResource_ReturnsItsTime()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([
                new Entity(WebResource.EntityLogicalName, Id) { [WebResource.Fields.ModifiedOn] = ServerModifiedOn }]));

        Assert.Equal(ServerModifiedOn, await CreateService().GetModifiedOnAsync(Id));
    }

    [Theory]
    [MemberData(nameof(FailureKinds))]
    public async Task ModifiedOn_ReadFailure_KeepsItsCode(string kind, string expectedCode)
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Make(kind));

        var error = await Assert.ThrowsAnyAsync<PpdsException>(() => CreateService().GetModifiedOnAsync(Id));

        Assert.Equal(expectedCode, error.ErrorCode);
    }

    [Fact]
    public async Task ModifiedOn_DoesNotExistFault_IsAServiceError_NotAbsence()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(DoesNotExist());

        var error = await Assert.ThrowsAsync<PpdsException>(() => CreateService().GetModifiedOnAsync(Id));

        Assert.Equal(ErrorCodes.External.ServiceUnavailable, error.ErrorCode);
    }

    [Fact]
    public async Task ModifiedOn_CancellationTheCallerAskedFor_StaysACancellation()
    {
        using var cts = new CancellationTokenSource();
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<EntityCollection>(new OperationCanceledException(cts.Token));
            });

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().GetModifiedOnAsync(Id, cts.Token));

        Assert.IsNotType<PpdsException>(cancellation);
        Assert.Equal(cts.Token, cancellation.CancellationToken);
    }

    [Fact]
    public async Task Unpublished_Success_ReturnsTheDraft()
    {
        var draft = new Entity(WebResource.EntityLogicalName, Id)
        {
            [WebResource.Fields.Content] = Convert.ToBase64String("draft();"u8.ToArray()),
            [WebResource.Fields.Name] = "new_/app.js",
            [WebResource.Fields.WebResourceType] = new OptionSetValue(3),
        };
        var response = new RetrieveUnpublishedResponse();
        response.Results["Entity"] = draft;
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var result = await CreateService().GetContentAsync(Id, published: false);

        Assert.Equal("draft();", result?.Content);
    }

    [Fact]
    public async Task Unpublished_CancellationTheCallerAskedFor_StaysACancellation()
    {
        using var cts = new CancellationTokenSource();
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<OrganizationResponse>(new OperationCanceledException(cts.Token));
            });

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().GetContentAsync(Id, published: false, cts.Token));

        Assert.IsNotType<PpdsException>(ex);
    }

    [Fact]
    public async Task Unpublished_NonDataverseFailure_PropagatesUnchanged()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidCastException("unexpected response type"));

        await Assert.ThrowsAsync<InvalidCastException>(() => CreateService().GetContentAsync(Id, published: false));
    }

    // "Also seen in the same file" in #2010: the text update throws coded PpdsExceptions, not KeyNotFound/InvalidOperation.

    [Fact]
    public async Task UpdateContent_UnknownId_IsWebResourceNotFound_WithoutTheIdInTheMessage()
    {
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection());

        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().UpdateContentAsync(Id, "x"));

        Assert.Equal(ErrorCodes.WebResource.NotFound, ex.ErrorCode);
        Assert.DoesNotContain(Id.ToString(), ex.UserMessage);
        _client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateContent_BinaryType_IsWebResourceNotEditable()
    {
        var png = new Entity(WebResource.EntityLogicalName, Id)
        {
            [WebResource.Fields.Name] = "new_/logo.png",
            [WebResource.Fields.WebResourceType] = new OptionSetValue(5),
        };
        _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityCollection([png]));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => CreateService().UpdateContentAsync(Id, "x"));

        Assert.Equal(ErrorCodes.WebResource.NotEditable, ex.ErrorCode);
        _client.Verify(c => c.UpdateAsync(It.IsAny<Entity>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
