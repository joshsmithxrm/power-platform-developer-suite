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
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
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
    [InlineData(null, false)]
    [InlineData("<importexportxml succeeded=\"success\" />", false)]
    [InlineData(null, true)]
    public async Task WithoutAReasonInTheImportJob_TheFaultIsGiven(string? data, bool unreadable)
    {
        var error = await ImportAsync(Fault(), () => unreadable ? throw new InvalidOperationException("No access.") : data);

        error.UserMessage.Should().Be($"Dataverse did not import the solution. {General}");
    }

    [Fact]
    public async Task WithoutAnAnswer_TheOutcomeIsNotKnown()
    {
        var error = await ImportAsync(new TimeoutException("The request timed out."), () => throw new InvalidOperationException("Not read"));

        error.UserMessage.Should().Be("The solution import got no answer, so it is not known whether it ran: The request timed out. " +
            $"Check it with: ppds import-jobs get {_jobId}");
    }

    private static FaultException<OrganizationServiceFault> Fault() =>
        new(new OrganizationServiceFault { ErrorCode = -2147188685, Message = General }, new FaultReason(General));

    private async Task<PpdsException> ImportAsync(Exception failure, Func<string?> data)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback((OrganizationRequest request, CancellationToken _) => _jobId = ((ImportSolutionRequest)request).ImportJobId)
            .ThrowsAsync(failure);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                ((QueryExpression)query).Criteria.Conditions.Single().Values.Single().Should().Be(_jobId);
                return new EntityCollection([new Entity(ImportJob.EntityLogicalName, _jobId) { [ImportJob.Fields.Data] = data() }]);
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var service = new SolutionService(pool.Object, new InactiveFakeShakedownGuard(), NullLogger<SolutionService>.Instance,
            Mock.Of<IMetadataQueryService>(), Mock.Of<IComponentNameResolver>(), Mock.Of<ICachedMetadataProvider>());

        return (await service.Invoking(s => s.ImportAsync([0])).Should().ThrowAsync<PpdsException>()).Which;
    }
}
