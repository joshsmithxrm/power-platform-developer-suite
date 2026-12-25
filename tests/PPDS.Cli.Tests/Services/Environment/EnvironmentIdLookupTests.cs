using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Organization;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Environment;

[Trait("Category", "Unit")]
public sealed class EnvironmentIdLookupTests
{
    private readonly Mock<IPooledClient> _client = new();
    private readonly Mock<IDataverseConnectionPool> _pool = new();
    private readonly ServiceProvider _services;

    public EnvironmentIdLookupTests()
    {
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _services = new ServiceCollection().AddSingleton(_pool.Object).BuildServiceProvider();
    }

    private void EnvironmentReports(string? environmentId)
        => _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveCurrentOrganizationResponse
            {
                Results = { ["Detail"] = new OrganizationDetail { EnvironmentId = environmentId } }
            });

    private static ResolvedConnectionInfo Connection(string? environmentId) => new()
    {
        Profile = new AuthProfile { Name = "test" },
        EnvironmentUrl = "https://myorg.crm.dynamics.com",
        EnvironmentId = environmentId
    };

    [Fact]
    public async Task TheSavedId_IsUsedWithoutAskingTheEnvironment()
    {
        var id = await EnvironmentIdLookup.RequireAsync(Connection("saved-id"), _services, CancellationToken.None);

        Assert.Equal("saved-id", id);
        _pool.Verify(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task WithoutASavedId_TheEnvironmentIsAsked(string? saved)
    {
        EnvironmentReports("reported-id");

        Assert.Equal("reported-id", await EnvironmentIdLookup.FindAsync(Connection(saved), _services, CancellationToken.None));
        Assert.Equal("reported-id", await EnvironmentIdLookup.RequireAsync(Connection(saved), _services, CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task WhenTheEnvironmentReportsNoneEither_FindGivesNull_AndRequireRefuses(string? reported)
    {
        EnvironmentReports(reported);

        Assert.Null(await EnvironmentIdLookup.FindAsync(Connection(null), _services, CancellationToken.None));
        var refusal = await Assert.ThrowsAsync<PpdsException>(
            () => EnvironmentIdLookup.RequireAsync(Connection(null), _services, CancellationToken.None));
        Assert.Equal(ErrorCodes.Validation.RequiredField, refusal.ErrorCode);
        Assert.Equal(ExitCodes.InvalidArguments, ExceptionMapper.ToExitCode(refusal));
        Assert.Equal(EnvironmentIdLookup.NotKnown, refusal.UserMessage);
        Assert.DoesNotContain("env select", refusal.UserMessage);
    }

    [Fact]
    public async Task WhenTheEnvironmentCannotBeAsked_FindGivesNoId_AndRequireShowsTheFailure()
    {
        var lost = new PPDS.Dataverse.Security.DataverseConnectionException("lost");
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(lost);

        Assert.Null(await EnvironmentIdLookup.FindAsync(Connection(null), _services, CancellationToken.None));
        var shown = await Assert.ThrowsAsync<PPDS.Dataverse.Security.DataverseConnectionException>(
            () => EnvironmentIdLookup.RequireAsync(Connection(null), _services, CancellationToken.None));
        Assert.Same(lost, shown);
        Assert.Equal(ExitCodes.ConnectionError, ExceptionMapper.ToExitCode(shown));
    }

    [Fact]
    public async Task ATimeoutThatArrivesAsACancellation_DoesNotFailFind()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("timed out"));

        Assert.Null(await EnvironmentIdLookup.FindAsync(Connection(null), _services, CancellationToken.None));
    }

    [Fact]
    public async Task ACancelledRead_IsNotSwallowed()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cancelled.Token));

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => EnvironmentIdLookup.FindAsync(Connection(null), _services, cancelled.Token));
    }
}
