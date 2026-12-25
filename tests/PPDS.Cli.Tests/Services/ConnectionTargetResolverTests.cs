using Moq;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using Xunit;

namespace PPDS.Cli.Tests.Services;

/// <summary>#1827: the Power Platform environment ID is resolved for the requested URL, never borrowed from another.</summary>
[Trait("Category", "Unit")]
public sealed class ConnectionTargetResolverTests
{
    private const string SavedUrl = "https://saved.crm.dynamics.com";
    private const string TargetUrl = "https://target.crm.dynamics.com";

    private static AuthProfile Profile(string? savedId = "env-saved") => new()
    {
        Name = "dev", AuthMethod = AuthMethod.DeviceCode, Cloud = CloudEnvironment.Public, TenantId = "tenant",
        Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = SavedUrl, DisplayName = "Saved", EnvironmentId = savedId }
    };

    private static ConnectionTargetResolver Resolver(Func<IReadOnlyList<DiscoveredEnvironmentId>> discover, List<int>? calls = null)
        => new(
            (_, _) => { calls?.Add(1); return Task.FromResult(discover()); },
            (_, _, _, _) => Task.FromResult(Mock.Of<IConnectionService>()));

    [Fact]
    public async Task SameHostDifferentOrganizationPath_UsesTheRequestedOrganizationsId()
    {
        var profile = Profile();
        profile.Environment!.Url = "https://org.invalid:8443/OrgA";
        var requested = "https://org.invalid:8443/orga";
        var resolver = Resolver(() => [new DiscoveredEnvironmentId(requested, "requested-id")]);
        Assert.Equal("requested-id", await resolver.ResolveEnvironmentIdAsync(profile, requested, CancellationToken.None));
    }

    [Theory]
    [InlineData(SavedUrl)]
    [InlineData("https://SAVED.crm.dynamics.com/")]
    public async Task SavedEnvironment_UsesTheSavedIdWithoutDiscovery(string url)
    {
        var calls = new List<int>();
        var resolver = Resolver(() => throw new InvalidOperationException("not expected"), calls);

        Assert.Equal("env-saved", await resolver.ResolveEnvironmentIdAsync(Profile(), url, CancellationToken.None));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task OtherEnvironment_UsesItsDiscoveredId_NotTheSavedOne()
    {
        var resolver = Resolver(() => new[]
        {
            new DiscoveredEnvironmentId(SavedUrl, "env-saved"), new DiscoveredEnvironmentId(TargetUrl + "/", "env-target")
        });

        Assert.Equal("env-target", await resolver.ResolveEnvironmentIdAsync(Profile(), TargetUrl, CancellationToken.None));
    }

    [Fact]
    public async Task SavedEnvironmentWithoutId_IsLookedUpByDiscovery()
    {
        var resolver = Resolver(() => new[] { new DiscoveredEnvironmentId(SavedUrl, "env-discovered") });

        Assert.Equal("env-discovered", await resolver.ResolveEnvironmentIdAsync(Profile(savedId: null), SavedUrl, CancellationToken.None));
    }

    [Fact]
    public async Task DiscoveredWithoutId_IsRefused()
    {
        var resolver = Resolver(() => new[] { new DiscoveredEnvironmentId(TargetUrl, null) });

        var ex = await Assert.ThrowsAsync<PpdsException>(() => resolver.ResolveEnvironmentIdAsync(Profile(), TargetUrl, CancellationToken.None));
        Assert.Equal(ErrorCodes.Connection.EnvironmentNotFound, ex.ErrorCode);
    }

    [Fact]
    public async Task Cancellation_IsNotReportedAsADiscoveryFailure()
    {
        var resolver = Resolver(() => throw new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.ResolveEnvironmentIdAsync(Profile(), TargetUrl, CancellationToken.None));
    }

    // #2634: the reason is the sign-in, and another attempt with it would not help.
    [Fact]
    public async Task AnApplicationSignIn_IsNamedAsTheReason()
    {
        var profile = Profile();
        profile.AuthMethod = AuthMethod.CertificateFile;
        var resolver = Resolver(() => throw new NotSupportedException("discovery"));

        var ex = await Assert.ThrowsAsync<PpdsException>(
            () => resolver.ResolveEnvironmentIdAsync(profile, TargetUrl, CancellationToken.None));

        Assert.Equal(ErrorCodes.Connection.DiscoveryFailed, ex.ErrorCode);
        Assert.Contains("signs in as an application", ex.UserMessage);
        Assert.Contains("browser or a device code", ex.UserMessage);
    }
}
