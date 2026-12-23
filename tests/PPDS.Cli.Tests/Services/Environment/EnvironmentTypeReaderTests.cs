using System.ServiceModel;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Organization;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Environment;

[Trait("Category", "Unit")]
public sealed class EnvironmentTypeReaderTests
{
    private readonly Mock<IPooledClient> _client = new();
    private readonly Mock<IDataverseConnectionPool> _pool = new();

    public EnvironmentTypeReaderTests()
        => _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);

    private DataverseEnvironmentTypeReader Reader() => new(_ => Task.FromResult<IDataverseConnectionPool?>(_pool.Object));

    private void Answers(Func<OrganizationResponse> answer)
        => _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveCurrentOrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(answer()));

    /// <summary>The numbers are the ones that Microsoft documents for OrganizationType.</summary>
    [Theory]
    [InlineData(5, false)]    // CustomerTest: sandbox
    [InlineData(6, false)]    // CustomerFreeTest: sandbox
    [InlineData(13, false)]   // Developer
    [InlineData(14, false)]   // Trial
    [InlineData(11, false)]   // EmailTrial
    [InlineData(0, true)]     // Customer: production
    [InlineData(12, true)]    // Default
    [InlineData(15, true)]    // Teams
    [InlineData(4242, true)]  // a type that PPDS does not know
    public async Task TheReportedType_IsProductionUnlessItIsASandboxDeveloperOrTrial(int organizationType, bool production)
    {
        Answers(() => new RetrieveCurrentOrganizationResponse
        {
            Results = { ["Detail"] = new OrganizationDetail { OrganizationType = (OrganizationType)organizationType } },
        });

        var type = EnvironmentConfigService.ParseDiscoveryType(await Reader().ReadAsync());

        Assert.Equal(production ? PPDS.Auth.Profiles.ProtectionLevel.Production : PPDS.Auth.Profiles.ProtectionLevel.Development,
            WriteProtectionResolver.ResolveForConfirmation(null, type));
        _client.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task AFailedRead_OrNoConnection_OrAnotherAnswer_GivesNoType()
    {
        Answers(() => throw new FaultException("not allowed"));
        Assert.Null(await Reader().ReadAsync());

        Answers(() => new OrganizationResponse());
        Assert.Null(await Reader().ReadAsync());

        Assert.Null(await new DataverseEnvironmentTypeReader(_ => Task.FromResult<IDataverseConnectionPool?>(null)).ReadAsync());
        Assert.Null(await new DataverseEnvironmentTypeReader(_ => throw new TimeoutException()).ReadAsync());
    }

    /// <summary>"Confirm the environment" would send somebody the wrong way who cannot sign in.</summary>
    [Fact]
    public async Task ARefusedSignIn_IsReportedAsItIs()
    {
        var reader = new DataverseEnvironmentTypeReader(_ => throw new InvalidOperationException("wrapped",
            new AuthenticationException("sign in again", ErrorCodes.Auth.InteractiveSignInBlocked)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync());
    }

    [Fact]
    public async Task ACancellation_IsPassedOn()
    {
        using var source = new CancellationTokenSource();
        var reader = new DataverseEnvironmentTypeReader(ct =>
        {
            source.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IDataverseConnectionPool?>(null);
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() => reader.ReadAsync(source.Token));
    }
}
