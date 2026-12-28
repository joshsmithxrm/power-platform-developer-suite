using System.Net.Http;
using System.ServiceModel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Services.SolutionComponents;
using PPDS.Cli.Services.Solutions;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Errors;

/// <summary>
/// #1672: services call a failed write by a name of their own, such as <c>Plugin.SetStateFailed</c>, which exits 2. When
/// Dataverse did not answer, the change may have been made, and the command exits 12. These run the real pooled client.
/// </summary>
[Trait("Category", "Unit")]
public class WriteWithoutAnswerTests
{
    public static TheoryData<string, Func<IDataverseConnectionPool, Task>, string> Writes() => new()
    {
        { "plugins enable", pool => Plugins(pool).EnableStepAsync(Guid.NewGuid()), ErrorCodes.Plugin.SetStateFailed },
        { "plugins disable", pool => Plugins(pool).DisableStepAsync(Guid.NewGuid()), ErrorCodes.Plugin.SetStateFailed },
        { "publish --all", pool => Solutions(pool).PublishAllAsync(), ErrorCodes.Solution.PublishFailed },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task ExitsWithIncomplete_AndARefusalKeepsItsCode(string command, Func<IDataverseConnectionPool, Task> write, string refusedCode)
    {
        foreach (var failure in new Exception[]
        {
            new TimeoutException("no answer"), new HttpRequestException("broken off", new IOException("closed")), new TaskCanceledException("no answer", new TimeoutException()),
        })
        {
            var unanswered = await Assert.ThrowsAnyAsync<Exception>(() => write(Pool(failure)));
            var error = ExceptionMapper.Map(unanswered);
            Assert.True((ErrorCodes.Operation.WriteNotConfirmed, ExitCodes.Incomplete) == (error.Code, ExceptionMapper.ToExitCode(unanswered)), $"{command}: {failure.GetType().Name} is {error.Code}");
            Assert.Contains("may have been made", error.Message);
        }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => write(Pool(
            new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = 1 }, "refused"))));
        Assert.Equal((refusedCode, ExitCodes.Failure), (ExceptionMapper.Map(refused).Code, ExceptionMapper.ToExitCode(refused)));
    }

    [Fact]
    public void AMoreExactCode_Stays()
    {
        var cause = new TimeoutException("no answer") { Data = { [ExceptionMapper.WriteNotAnsweredKey] = true } };

        Assert.Equal(ErrorCodes.Operation.WriteNotConfirmed, ExceptionMapper.Map(cause).Code);
        Assert.Equal(ErrorCodes.Flow.OutcomeUnknown, ExceptionMapper.Map(new PpdsException(ErrorCodes.Flow.OutcomeUnknown, "x", cause)).Code);
        Assert.Equal(ErrorCodes.Connection.Timeout, ExceptionMapper.Map(new PpdsException(ErrorCodes.Connection.Timeout, "x", new TimeoutException("a read"))).Code);
    }

    private static PluginRegistrationService Plugins(IDataverseConnectionPool pool)
        => new(pool, new InactiveFakeShakedownGuard(), NullLogger<PluginRegistrationService>.Instance);

    private static SolutionService Solutions(IDataverseConnectionPool pool)
        => new(pool, new InactiveFakeShakedownGuard(), NullLogger<SolutionService>.Instance,
            Mock.Of<IMetadataQueryService>(), Mock.Of<IComponentNameResolver>(), Mock.Of<ICachedMetadataProvider>());

    private static IDataverseConnectionPool Pool(Exception failure)
    {
        var client = new Mock<IDataverseClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>())).ThrowsAsync(failure);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        client.Setup(c => c.Execute(It.IsAny<OrganizationRequest>())).Throws(failure);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PooledClient(client.Object, "primary", _ => { }));
        return pool.Object;
    }
}
