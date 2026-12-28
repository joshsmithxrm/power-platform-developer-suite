using System.ServiceModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Services;
using PPDS.Cli.Services.ConnectionReferences;
using PPDS.Cli.Services.EnvironmentVariables;
using PPDS.Cli.Services.Flows;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.Roles;
using PPDS.Cli.Services.Users;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Cli.Tests.Services.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Services;

/// <summary>A record that does not exist is "not found", decided by Dataverse's error code and not by the words.</summary>
[Trait("Category", "Unit")]
public class MissingRecordTests
{
    private const int PrivilegeDenied = unchecked((int)0x80040220);
    private static readonly Guid Missing = new("0a4f6a5e-6f0e-4a55-9d7b-3f1f5a8f7c01");
    private static readonly Guid Present = new("0a4f6a5e-6f0e-4a55-9d7b-3f1f5a8f7c02");

    public static TheoryData<string> Calls() =>
        ["trace", "trace delete", "user", "role", "flow", "connection reference", "environment variable"];

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task AMissingRecord_IsNotFound_InAnyLanguage(string call)
    {
        // The words of a live answer, and those of an environment in another language.
        foreach (var words in new[] { "Entity 'x' With Id = 1 Does Not Exist", "Entität 'x' mit ID = 1 ist nicht vorhanden" })
        {
            var result = await Run(call, Fault(MissingRecord.ErrorCode, words));

            result.Should().Be(call == "trace delete" ? false : null);
        }
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task AnotherFailure_IsNotTakenForAMissingRecord(string call)
    {
        var failure = Fault(PrivilegeDenied, "The privilege does not exist for this user");

        var act = () => Run(call, failure);

        (await act.Should().ThrowAsync<FaultException<OrganizationServiceFault>>()).Which.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task DeletingTraces_SkipsTheMissingOne_AndDeletesTheOthers()
    {
        var deleted = new List<Guid>();
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid id, CancellationToken _) =>
            {
                if (id == Missing) return Task.FromException(Fault(MissingRecord.ErrorCode, "Does Not Exist"));
                deleted.Add(id);
                return Task.CompletedTask;
            });

        var count = await Traces(Pool(client)).DeleteByIdsAsync([Missing, Present]);

        count.Should().Be(1);
        deleted.Should().Equal(Present);
    }

    private static FaultException<OrganizationServiceFault> Fault(int code, string words) =>
        new(new OrganizationServiceFault { ErrorCode = code, Message = words }, new FaultReason(words));

    private static async Task<object?> Run(string call, Exception failure)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<ColumnSet>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        client.Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var pool = Pool(client);
        var guard = new InactiveFakeShakedownGuard();
        return call switch
        {
            "trace" => await Traces(pool).GetAsync(Missing),
            "trace delete" => await Traces(pool).DeleteAsync(Missing),
            "user" => await new UserService(pool, NullLogger<UserService>.Instance).GetByIdAsync(Missing),
            "role" => await new RoleService(pool, guard, NullLogger<RoleService>.Instance).GetByIdAsync(Missing),
            "flow" => await new FlowService(pool, NullLogger<FlowService>.Instance).GetByIdAsync(Missing),
            "connection reference" => await new ConnectionReferenceService(guard, pool, Mock.Of<IFlowService>(),
                NullLogger<ConnectionReferenceService>.Instance).GetByIdAsync(Missing),
            "environment variable" => await new EnvironmentVariableService(pool, guard,
                NullLogger<EnvironmentVariableService>.Instance).GetByIdAsync(Missing),
            _ => throw new ArgumentOutOfRangeException(nameof(call)),
        };
    }

    private static PluginTraceService Traces(IDataverseConnectionPool pool) =>
        new(pool, new InactiveFakeShakedownGuard(), NullLogger<PluginTraceService>.Instance);

    private static IDataverseConnectionPool Pool(Mock<IPooledClient> client)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(1);
        return pool.Object;
    }
}
