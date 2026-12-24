using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using PPDS.Auth;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using Xunit;

namespace PPDS.Auth.Tests.Discovery;

public class EnvironmentResolutionTests
{
    [Theory]
    [InlineData(AuthMethod.ClientSecret)]
    [InlineData(AuthMethod.CertificateFile)]
    [InlineData(AuthMethod.CertificateStore)]
    public async Task SpnAuth_NameIdentifier_RoutesBapDiscovery(AuthMethod authMethod)
    {
        var profile = new AuthProfile { AuthMethod = authMethod };
        using var service = new EnvironmentResolutionService(profile);

        var result = await service.ResolveAsync("MyEnvironment");

        result.Success.Should().BeFalse(because: "BAP discovery will fail without real credentials");
        result.ErrorMessage.Should().Contain("BAP",
            because: "SPN auth should route to BAP discovery for name-based resolution");
    }

    /// <summary>
    /// Without libsecret, a failed connection or lookup keeps the connection code that it had before the error got a text of
    /// its own (#2547), so that the exit code stays. A keyring that refuses keeps its own code.
    /// </summary>
    [Theory]
    [InlineData("https://org.crm.dynamics.com", true, "Connection.Failed")]
    [InlineData("MyEnvironment", true, "Connection.DiscoveryFailed")]
    [InlineData("https://org.crm.dynamics.com", false, "Auth.CredentialStoreFailure")]
    [InlineData("MyEnvironment", false, "Auth.CredentialStoreFailure")]
    public async Task ASecretThatCannotBeRead_HasTheCodeOfWhatFailed(string identifier, bool libraryMissing, string code)
    {
        var failure = libraryMissing
            ? NativeCredentialStore.KeyringLibraryMissing(new DllNotFoundException("Unable to load shared library"))
            : new AuthenticationException("Credential store read failed: locked", "Auth.CredentialStoreFailure");
        var store = new Mock<ISecureCredentialStore>();
        store.Setup(s => s.GetAsync("app-id", It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var profile = new AuthProfile { AuthMethod = AuthMethod.ClientSecret, ApplicationId = "app-id", TenantId = "tenant" };
        using var service = new EnvironmentResolutionService(profile, credentialStore: store.Object);

        var result = await service.ResolveAsync(identifier);

        result.ErrorCode.Should().Be(code);
        result.ErrorMessage.Should().Contain(failure.Message);
        store.VerifyAll();
        if (libraryMissing) result.Cause.Should().BeSameAs(failure);
    }

    [Theory]
    [InlineData(AuthMethod.ManagedIdentity)]
    [InlineData(AuthMethod.GitHubFederated)]
    [InlineData(AuthMethod.AzureDevOpsFederated)]
    [InlineData(AuthMethod.UsernamePassword)]
    public async Task UnsupportedAuth_NameIdentifier_ReturnsHelpfulError(AuthMethod authMethod)
    {
        var profile = new AuthProfile { AuthMethod = authMethod };
        using var service = new EnvironmentResolutionService(profile);

        var result = await service.ResolveAsync("MyEnvironment");

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("does not support name-based environment resolution",
            because: $"{authMethod} cannot use either GDS or BAP for discovery");
    }

    [Theory]
    [InlineData(AuthMethod.ClientSecret)]
    [InlineData(AuthMethod.CertificateFile)]
    [InlineData(AuthMethod.CertificateStore)]
    public void BapDiscovery_SupportsSpnAuthMethods(AuthMethod authMethod)
    {
        BapEnvironmentService.SupportsAuthMethod(authMethod).Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser)]
    [InlineData(AuthMethod.DeviceCode)]
    [InlineData(AuthMethod.ManagedIdentity)]
    [InlineData(AuthMethod.GitHubFederated)]
    [InlineData(AuthMethod.AzureDevOpsFederated)]
    public void BapDiscovery_DoesNotSupportOtherAuthMethods(AuthMethod authMethod)
    {
        BapEnvironmentService.SupportsAuthMethod(authMethod).Should().BeFalse();
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser)]
    [InlineData(AuthMethod.DeviceCode)]
    public void Interactive_SupportsGlobalDiscovery(AuthMethod authMethod)
    {
        GlobalDiscoveryService.SupportsGlobalDiscovery(authMethod).Should().BeTrue();
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser)]
    [InlineData(AuthMethod.DeviceCode)]
    public async Task Interactive_NameIdentifier_RoutesGlobalDiscovery(AuthMethod authMethod)
    {
        // AC-27: an interactive auth method with a name (not URL) identifier resolves through
        // Global Discovery, not BAP. Both discovery services are fakes: the real Global Discovery
        // service signs in (browser or device code) and calls the real discovery endpoint.
        var profile = new AuthProfile { AuthMethod = authMethod };
        var globalDiscovery = new FakeDiscoveryService(new DiscoveredEnvironment
        {
            FriendlyName = "MyEnvironment",
            UniqueName = "myenvironment",
            ApiUrl = "https://myenvironment.crm.dynamics.com",
        });
        var bapFactoryCalls = 0;
        AuthProfile? profileGivenToGlobalDiscovery = null;
        using var service = new EnvironmentResolutionService(
            profile,
            deviceCodeCallback: null,
            credentialStore: null,
            createGlobalDiscovery: p =>
            {
                profileGivenToGlobalDiscovery = p;
                return globalDiscovery;
            },
            createBapDiscovery: (_, _, _) =>
            {
                Interlocked.Increment(ref bapFactoryCalls);
                throw new InvalidOperationException("interactive auth must not route to BAP discovery");
            });

        var result = await service.ResolveAsync("MyEnvironment");

        result.Success.Should().BeTrue(because: result.ErrorMessage);
        result.Method.Should().Be(ResolutionMethod.GlobalDiscovery);
        result.Environment!.Url.Should().Be("https://myenvironment.crm.dynamics.com");
        globalDiscovery.Calls.Should().Be(1);
        globalDiscovery.Disposed.Should().BeTrue(because: "the resolver disposes the discovery service it created");
        profileGivenToGlobalDiscovery.Should().BeSameAs(profile);
        bapFactoryCalls.Should().Be(0, because: "interactive auth must not fall through to BAP discovery");
    }

    [Theory]
    [InlineData(AuthMethod.ClientSecret)]
    [InlineData(AuthMethod.CertificateFile)]
    [InlineData(AuthMethod.CertificateStore)]
    public async Task SpnAuth_NameIdentifier_ResolvesThroughBapDiscovery_AndDisposesIt(AuthMethod authMethod)
    {
        var profile = new AuthProfile { AuthMethod = authMethod };
        var store = new Mock<ISecureCredentialStore>().Object;
        var bap = new FakeDiscoveryService(new DiscoveredEnvironment
        {
            FriendlyName = "MyEnvironment",
            ApiUrl = "https://myenvironment.crm.dynamics.com",
        });
        ISecureCredentialStore? storeGivenToBap = null;
        var globalDiscoveryCalls = 0;
        using var service = new EnvironmentResolutionService(
            profile,
            deviceCodeCallback: null,
            credentialStore: store,
            createGlobalDiscovery: _ =>
            {
                Interlocked.Increment(ref globalDiscoveryCalls);
                throw new InvalidOperationException("service principals must not route to Global Discovery");
            },
            createBapDiscovery: (p, s, _) =>
            {
                p.Should().BeSameAs(profile);
                storeGivenToBap = s;
                return Task.FromResult<IEnvironmentDiscoveryService>(bap);
            });

        var result = await service.ResolveAsync("MyEnvironment");

        result.Success.Should().BeTrue(because: result.ErrorMessage);
        result.Method.Should().Be(ResolutionMethod.BapDiscovery);
        result.Environment!.Url.Should().Be("https://myenvironment.crm.dynamics.com");
        bap.Calls.Should().Be(1);
        bap.Disposed.Should().BeTrue(because: "the resolver disposes the BAP discovery service it created");
        storeGivenToBap.Should().BeSameAs(store);
        globalDiscoveryCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("https://org.crm.dynamics.com")]
    [InlineData("https://myorg.crm4.dynamics.com")]
    public async Task UrlIdentifier_AttemptsDirectConnection(string url)
    {
        var profile = new AuthProfile { AuthMethod = AuthMethod.ClientSecret };
        using var service = new EnvironmentResolutionService(profile);

        var result = await service.ResolveAsync(url);

        result.Success.Should().BeFalse(because: "no real credentials provided");
        result.ErrorMessage.Should().Contain("Direct connection failed");
    }

    [Fact]
    public void BapDiscovery_EnumValue_Exists()
    {
        ResolutionMethod.BapDiscovery.Should().BeDefined();
        ((int)ResolutionMethod.BapDiscovery).Should().Be(2);
    }

    [Fact]
    public async Task EmptyIdentifier_ReturnsError()
    {
        var profile = new AuthProfile { AuthMethod = AuthMethod.ClientSecret };
        using var service = new EnvironmentResolutionService(profile);

        var result = await service.ResolveAsync("");

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("required");
    }

    [Fact]
    public void EnvironmentNotFoundMessage_ListsAvailableNames()
    {
        // AC-34: not-found branch lists the available environment names.
        var environments = new[]
        {
            new DiscoveredEnvironment { FriendlyName = "QA Dev" },
            new DiscoveredEnvironment { FriendlyName = "QA Test" },
            new DiscoveredEnvironment { FriendlyName = "Prod" },
        };

        var message = EnvironmentResolutionService.BuildEnvironmentNotFoundMessage(
            "Staging", environments);

        message.Should().Contain("'Staging'");
        message.Should().Contain("not found");
        message.Should().Contain("QA Dev");
        message.Should().Contain("QA Test");
        message.Should().Contain("Prod");
    }

    [Fact]
    public void EnvironmentNotFoundMessage_HandlesEmptyList()
    {
        var message = EnvironmentResolutionService.BuildEnvironmentNotFoundMessage(
            "Staging", Array.Empty<DiscoveredEnvironment>());

        message.Should().Contain("'Staging'");
        message.Should().Contain("not found");
        message.Should().Contain("No environments");
    }

    [Fact]
    public void EnvironmentNotFoundMessage_TruncatesLongLists()
    {
        var environments = Enumerable.Range(0, 25)
            .Select(i => new DiscoveredEnvironment { FriendlyName = $"Env-{i}" })
            .ToArray();

        var message = EnvironmentResolutionService.BuildEnvironmentNotFoundMessage(
            "Staging", environments);

        message.Should().Contain("Env-0");
        message.Should().Contain("Env-9");
        message.Should().Contain("(+15 more)");
    }

    // #1834: env select, auth update and the daemon's env/select resolve names through this service. A part of
    // one environment's URL or name is refused as not found, listing the near match, and nothing resolves.
    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser, "test")]
    [InlineData(AuthMethod.InteractiveBrowser, "Latest")]
    [InlineData(AuthMethod.ClientSecret, "test")]
    [InlineData(AuthMethod.ClientSecret, "Latest")]
    public async Task PartialIdentifier_IsNotFound_AndListsNearMatch(AuthMethod authMethod, string identifier)
    {
        using var service = CreateService(authMethod,
            new DiscoveredEnvironment { FriendlyName = "Contoso Latest", UniqueName = "unqlatest", ApiUrl = "https://contoso-latest.crm.dynamics.com" },
            new DiscoveredEnvironment { FriendlyName = "Contoso Dev", UniqueName = "unqdev", ApiUrl = "https://contoso-dev.crm.dynamics.com" });

        var result = await service.ResolveAsync(identifier);

        result.Success.Should().BeFalse();
        result.Environment.Should().BeNull();
        result.ErrorCode.Should().Be(AuthErrorCodes.EnvironmentNotFound);
        result.ErrorMessage.Should().Contain("Contoso Latest (https://contoso-latest.crm.dynamics.com)");
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser)]
    [InlineData(AuthMethod.ClientSecret)]
    public async Task DuplicateFriendlyName_IsAmbiguous_AndListsBoth(AuthMethod authMethod)
    {
        using var service = CreateService(authMethod,
            new DiscoveredEnvironment { FriendlyName = "Sales", UniqueName = "unq1", ApiUrl = "https://sales-one.crm.dynamics.com" },
            new DiscoveredEnvironment { FriendlyName = "Sales", UniqueName = "unq2", ApiUrl = "https://sales-two.crm.dynamics.com" });

        var result = await service.ResolveAsync("sales");

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(AuthErrorCodes.EnvironmentAmbiguous);
        result.ErrorMessage.Should().Contain("https://sales-one.crm.dynamics.com").And.Contain("https://sales-two.crm.dynamics.com");
    }

    private static EnvironmentResolutionService CreateService(AuthMethod authMethod, params DiscoveredEnvironment[] environments)
    {
        var discovery = new FakeDiscoveryService(environments);
        return new EnvironmentResolutionService(
            new AuthProfile { AuthMethod = authMethod },
            deviceCodeCallback: null,
            credentialStore: null,
            createGlobalDiscovery: _ => discovery,
            createBapDiscovery: (_, _, _) => Task.FromResult<IEnvironmentDiscoveryService>(discovery));
    }

    private sealed class FakeDiscoveryService : IEnvironmentDiscoveryService, IDisposable
    {
        private readonly IReadOnlyList<DiscoveredEnvironment> _environments;
        private int _calls;

        public FakeDiscoveryService(params DiscoveredEnvironment[] environments) => _environments = environments;

        public int Calls => Volatile.Read(ref _calls);

        public bool Disposed { get; private set; }

        public Task<IReadOnlyList<DiscoveredEnvironment>> DiscoverEnvironmentsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(_environments);
        }

        public void Dispose() => Disposed = true;
    }
}
