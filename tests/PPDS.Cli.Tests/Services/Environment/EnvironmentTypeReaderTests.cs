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
using PPDS.Dataverse.Security;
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
    [InlineData(4, true)]     // Secondary: production
    [InlineData(12, true)]    // Default
    [InlineData(15, true)]    // Teams
    [InlineData(4242, true)]  // a type that PPDS does not know
    public async Task TheReportedType_IsProductionUnlessItIsASandboxDeveloperOrTrial(int organizationType, bool production)
    {
        Answers(() => Organization((OrganizationType)organizationType, (EndpointType.WebApplication, Web)));

        var type = EnvironmentConfigService.ParseDiscoveryType((await Reader().ReadAsync())!.Type);

        Assert.Equal(production ? PPDS.Auth.Profiles.ProtectionLevel.Production : PPDS.Auth.Profiles.ProtectionLevel.Development,
            WriteProtectionResolver.ResolveForConfirmation(null, type));
        _client.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task EveryAddressOfTheEnvironment_IsReported()
    {
        const string service = "https://org.api.crm.dynamics.com/XRMServices/2011/Organization.svc";
        Answers(() => Organization(OrganizationType.Developer,
            (EndpointType.WebApplication, Web), (EndpointType.OrganizationService, service)));

        var reported = await Reader().ReadAsync();

        Assert.Equal("Developer", reported!.Type);
        Assert.Equal([Web, service], reported.Addresses);
    }

    /// <summary>Then a type saved under another address could not be found, so the reported sandbox must not count.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not an address")]
    public async Task AnAnswerWithoutTheEnvironmentsOwnAddress_CountsAsUnread(string? address)
    {
        Answers(() => address is null
            ? Organization(OrganizationType.CustomerTest)
            : Organization(OrganizationType.CustomerTest, (EndpointType.WebApplication, address)));

        Assert.Null(await Reader().ReadAsync());
    }

    private const string Web = "https://org.crm.dynamics.com/";

    private static RetrieveCurrentOrganizationResponse Organization(
        OrganizationType type, params (EndpointType Type, string Address)[] endpoints)
    {
        var organization = new OrganizationDetail { OrganizationType = type };
        foreach (var (endpoint, address) in endpoints)
            organization.Endpoints.Add(endpoint, address);
        return new RetrieveCurrentOrganizationResponse { Results = { ["Detail"] = organization } };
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

    /// <summary>As the pool throws it for an address that does not exist (#2551).</summary>
    [Fact]
    public async Task AFailedConnection_IsReportedAsItIs()
    {
        _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataverseConnectionException("profile", "Failed to create seed after 3 attempts", new InvalidOperationException()));

        await Assert.ThrowsAsync<DataverseConnectionException>(() => Reader().ReadAsync());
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
