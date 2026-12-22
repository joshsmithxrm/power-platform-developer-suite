using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.WebApi;
using Xunit;

namespace PPDS.Cli.Tests.Services;

/// <summary>
/// The services that need a Power Platform API token accept a certificate profile. Each of them chose its own token
/// provider and refused every service principal that does not use a client secret.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CertificateProfileTokenTests
{
    private const string Url = "https://org.crm.dynamics.com";

    private static readonly AuthProfile Profile = new()
    {
        Name = "agent",
        AuthMethod = AuthMethod.CertificateFile,
        ApplicationId = "app-id",
        TenantId = "tenant-id",
        CertificatePath = "agent.pfx"
    };

    private static ServiceProvider Services() => new ServiceCollection()
        .AddLogging()
        .AddCliApplicationServices()
        .AddSingleton(Mock.Of<ISecureCredentialStore>())
        .AddSingleton(new ResolvedConnectionInfo { Profile = Profile, EnvironmentUrl = Url, EnvironmentId = "env-id" })
        .BuildServiceProvider();

    [Fact]
    public async Task ApiRequests_AcceptACertificateProfile()
    {
        await using var services = Services();
        Assert.NotNull(services.GetRequiredService<IRawWebApiService>());
    }

    [Fact]
    public async Task Connections_AcceptACertificateProfile()
    {
        await using var services = Services();
        Assert.NotNull(services.GetRequiredService<IConnectionService>());
    }

    [Fact]
    public async Task ConnectionsOfAnotherEnvironment_AcceptACertificateProfile()
        => Assert.NotNull(await ConnectionTargetResolver.CreateConnectionServiceAsync(
            Profile, "env-id", Mock.Of<ISecureCredentialStore>(), NullLogger<ConnectionService>.Instance, CancellationToken.None));

    [Fact]
    public void SqlQueries_AcceptACertificateProfile()
        => Assert.NotNull(TdsQueryExecutorFactory.Create(Profile, Url, Mock.Of<ISecureCredentialStore>()));
}
