using System.ServiceModel;
using FluentAssertions;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.SolutionComponents;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Cli.Tests.Services.Solutions;

/// <summary>A failed solution import says why it failed.</summary>
public class SolutionImportFailureTests
{
    private const string General = "ImportSolution failed.";
    private Guid _jobId;

    [Fact]
    public async Task ReasonInTheImportJob_IsGiven()
    {
        var error = await ImportAsync(Fault(), () =>
            "<importexportxml succeeded=\"failure\" status=\"The publisher prefix is not valid\" errorcode=\"-2147188685\" />");

        error.ErrorCode.Should().Be(ErrorCodes.Solution.ImportFailed);
        error.UserMessage.Should().Be("Dataverse did not import the solution. The publisher prefix is not valid. (0x80048033) " +
            $"Full result: ppds import-jobs data {_jobId}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<importexportxml")]
    [InlineData("<importexportxml />")]
    [InlineData("<importexportxml succeeded=\"failure\" status=\"\" />")]
    [InlineData("throw")]
    public async Task WithoutAReasonInTheImportJob_TheServersMessageIsGiven(string? data)
    {
        var error = await ImportAsync(Fault(), () => data == "throw" ? throw new InvalidOperationException("No access.") : data);

        error.ErrorCode.Should().Be(ErrorCodes.Solution.ImportFailed);
        error.UserMessage.Should().Be($"Dataverse did not import the solution. {General}");
    }

    [Fact]
    public async Task FaultThatThePooledClientTookForASignInFailure_IsARefusal()
    {
        var error = await ImportAsync(DataverseAuthenticationException.FromException(Fault()), () => null);

        error.ErrorCode.Should().Be(ErrorCodes.Solution.ImportFailed);
        error.UserMessage.Should().Be($"Dataverse did not import the solution. {General}");
    }

    [Fact]
    public async Task RejectedSignIn_IsAFailure()
    {
        var error = await ImportAsync(new DataverseAuthenticationException("Your session has expired.", true, new InvalidOperationException()), () => null);

        error.ErrorCode.Should().Be(ErrorCodes.Solution.ImportFailed);
        error.UserMessage.Should().Be("Dataverse did not import the solution. Your session has expired.");
    }

    [Fact]
    public async Task RefusalOfAnImportWhoseJobSucceeded_IsUnconfirmed()
    {
        var error = await ImportAsync(Fault(), () => "<importexportxml succeeded=\"success\" />");

        error.ErrorCode.Should().Be(ErrorCodes.Solution.ImportUnconfirmed);
        error.UserMessage.Should().Contain("says that the import succeeded").And.Contain(General).And.EndWith($"ppds import-jobs data {_jobId}");
    }

    public static TheoryData<Exception> LostAnswers() => new()
    {
        new TimeoutException("No answer."),
        new CommunicationException("No answer."),
        new TaskCanceledException("No answer.") // an HTTP timeout: the caller did not cancel
    };

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task WithoutAnAnswer_TheImportIsUnconfirmed(Exception failure)
    {
        var error = await ImportAsync(failure, () => throw new InvalidOperationException("Not read"));

        error.ErrorCode.Should().Be(ErrorCodes.Solution.ImportUnconfirmed);
        error.UserMessage.Should().StartWith("The solution import got no answer, so it is not known whether it ran: No answer. " +
            $"Check it with: ppds import-jobs get {_jobId}");
    }

    [Fact]
    public async Task CancelledImport_GivesTheJobAndKeepsTheClientUntilTheRequestEnds()
    {
        // As Dataverse's client does, the request goes on after the caller cancels.
        var answer = new TaskCompletionSource<OrganizationResponse>();
        var released = new TaskCompletionSource();
        var client = Client(() => answer.Task, () => null);
        client.Setup(c => c.DisposeAsync()).Returns(() => { released.SetResult(); return ValueTask.CompletedTask; });
        using var cancellation = new CancellationTokenSource();

        var import = Service(client).ImportAsync([0], cancellationToken: cancellation.Token);
        await cancellation.CancelAsync();

        var error = (await FluentActions.Awaiting(() => import.WaitAsync(TimeSpan.FromSeconds(30))).Should().ThrowAsync<OperationCanceledException>()).Which;
        error.Message.Should().Contain("may still run").And.Contain($"ppds import-jobs get {_jobId}");
        released.Task.IsCompleted.Should().BeFalse("the request still uses the client");
        answer.SetException(new TimeoutException());
        await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ImportCancelledBeforeItIsSent_SaysNothingAboutAJob()
    {
        var client = Client(() => throw new InvalidOperationException("Sent"), () => null);

        // Cancelled while the connection is taken, after the environment check.
        using var cancellation = new CancellationTokenSource();
        var error = await Service(client, onConnect: cancellation.Cancel).Invoking(s => s.ImportAsync([0], cancellationToken: cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        error.Which.Message.Should().NotContain("import-jobs");
        client.Verify(c => c.DisposeAsync(), Times.Once);
    }

    private static FaultException<OrganizationServiceFault> Fault() =>
        new(new OrganizationServiceFault { ErrorCode = -2147188685, Message = General }, new FaultReason(General));

    private async Task<PpdsException> ImportAsync(Exception failure, Func<string?> data)
    {
        var client = Client(() => Task.FromException<OrganizationResponse>(failure), data);
        var error = await Service(client).Invoking(s => s.ImportAsync([0])).Should().ThrowAsync<PpdsException>();
        client.Verify(c => c.DisposeAsync(), Times.Once);
        return error.Which;
    }

    private Mock<IPooledClient> Client(Func<Task<OrganizationResponse>> answer, Func<string?> data)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((OrganizationRequest request, CancellationToken _) =>
            {
                _jobId = ((ImportSolutionRequest)request).ImportJobId;
                return answer();
            });
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                ((QueryExpression)query).Criteria.Conditions.Single().Values.Single().Should().Be(_jobId);
                return new EntityCollection([new Entity(ImportJob.EntityLogicalName, _jobId) { [ImportJob.Fields.Data] = data() }]);
            });
        return client;
    }

    private static SolutionService Service(Mock<IPooledClient> client, Action? onConnect = null)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => onConnect?.Invoke())
            .ReturnsAsync(client.Object);
        return new SolutionService(pool.Object, new InactiveFakeShakedownGuard(), NullLogger<SolutionService>.Instance,
            Mock.Of<IMetadataQueryService>(), Mock.Of<IComponentNameResolver>(), Mock.Of<ICachedMetadataProvider>(),
            TestEnvironmentConfirmation.Create());
    }
}
