using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using FluentAssertions;
using Moq;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Auth.Tests.Infrastructure;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

public class PowerPlatformTokenProviderTests
{
    [Fact]
    public void Constructor_UserDelegated_SetsProperties()
    {
        using var provider = new PowerPlatformTokenProvider(
            CloudEnvironment.Public,
            "tenant-id",
            "user@example.com",
            "home-account-id");

        // Provider should be created without throwing
        provider.Should().NotBeNull();
    }

    [Fact]
    public void Constructor_ClientCredentials_RequiresApplicationId()
    {
        var act = () => new PowerPlatformTokenProvider(null!, "secret", "tenant-id");

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("applicationId");
    }

    [Fact]
    public void Constructor_ClientCredentials_RequiresClientSecret()
    {
        var act = () => new PowerPlatformTokenProvider("app-id", null!, "tenant-id");

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("clientSecret");
    }

    [Fact]
    public void Constructor_ClientCredentials_RequiresTenantId()
    {
        var act = () => new PowerPlatformTokenProvider("app-id", "secret", null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("tenantId");
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser)]
    [InlineData(AuthMethod.DeviceCode)]
    public void FromProfile_UserDelegated_CreatesProvider(AuthMethod authMethod)
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = authMethod,
            Cloud = CloudEnvironment.Public,
            TenantId = "tenant-id",
            Username = "user@example.com",
            HomeAccountId = "home-account-id"
        };

        using var provider = PowerPlatformTokenProvider.FromProfile(profile);

        provider.Should().NotBeNull();
    }

    [Fact]
    public void FromProfile_ClientSecret_ThrowsWithMessage()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.ClientSecret,
            ApplicationId = "app-id",
            TenantId = "tenant-id"
        };

        var act = () => PowerPlatformTokenProvider.FromProfile(profile);

        act.Should().Throw<AuthenticationException>()
            .WithMessage("*Cannot create user-delegated*FromProfileWithSecret*");
    }

    [Fact]
    public void FromProfile_UnsupportedAuthMethod_Throws()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.UsernamePassword // Not supported for Power Platform tokens
        };

        var act = () => PowerPlatformTokenProvider.FromProfile(profile);

        act.Should().Throw<AuthenticationException>()
            .WithMessage("*not supported for Power Platform API tokens*");
    }

    [Fact]
    public void FromProfileWithSecret_ValidProfile_CreatesProvider()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.ClientSecret,
            ApplicationId = "app-id",
            TenantId = "tenant-id",
            Cloud = CloudEnvironment.Public
        };

        using var provider = PowerPlatformTokenProvider.FromProfileWithSecret(profile, "client-secret");

        provider.Should().NotBeNull();
    }

    [Fact]
    public void FromProfileWithSecret_WrongAuthMethod_Throws()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.InteractiveBrowser
        };

        var act = () => PowerPlatformTokenProvider.FromProfileWithSecret(profile, "secret");

        act.Should().Throw<AuthenticationException>()
            .WithMessage("*must be ClientSecret*");
    }

    [Fact]
    public void FromProfileWithSecret_MissingApplicationId_Throws()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.ClientSecret,
            TenantId = "tenant-id"
        };

        var act = () => PowerPlatformTokenProvider.FromProfileWithSecret(profile, "secret");

        act.Should().Throw<AuthenticationException>()
            .WithMessage("*ApplicationId is required*");
    }

    [Fact]
    public void FromProfileWithSecret_MissingTenantId_Throws()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.ClientSecret,
            ApplicationId = "app-id"
        };

        var act = () => PowerPlatformTokenProvider.FromProfileWithSecret(profile, "secret");

        act.Should().Throw<AuthenticationException>()
            .WithMessage("*TenantId is required*");
    }

    [Fact]
    public void FromProfileWithSecret_NullSecret_Throws()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.ClientSecret,
            ApplicationId = "app-id",
            TenantId = "tenant-id"
        };

        var act = () => PowerPlatformTokenProvider.FromProfileWithSecret(profile, null!);

        act.Should().Throw<AuthenticationException>()
            .WithMessage("*Client secret not found*");
    }

    [Fact]
    public async Task GetTokenForResourceAsync_NullResource_Throws()
    {
        using var provider = new PowerPlatformTokenProvider();

        var act = async () => await provider.GetTokenForResourceAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("resource");
    }

    [Fact]
    public async Task GetTokenForResourceAsync_EmptyResource_Throws()
    {
        using var provider = new PowerPlatformTokenProvider();

        var act = async () => await provider.GetTokenForResourceAsync("");

        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithParameterName("resource");
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        var provider = new PowerPlatformTokenProvider();

        provider.Dispose();
        provider.Dispose(); // Should not throw

        // No assertion needed - just verifying no exception
    }
}

public class PowerPlatformTokenTests
{
    [Fact]
    public void IsExpired_FutureExpiration_ReturnsFalse()
    {
        var token = new PowerPlatformToken
        {
            AccessToken = "test-token",
            ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
            Resource = "https://api.powerapps.com"
        };

        token.IsExpired().Should().BeFalse();
    }

    [Fact]
    public void IsExpired_PastExpiration_ReturnsTrue()
    {
        var token = new PowerPlatformToken
        {
            AccessToken = "test-token",
            ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(-1),
            Resource = "https://api.powerapps.com"
        };

        token.IsExpired().Should().BeTrue();
    }

    [Fact]
    public void IsExpired_WithinBuffer_ReturnsTrue()
    {
        var token = new PowerPlatformToken
        {
            AccessToken = "test-token",
            ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(3), // Within 5-minute buffer
            Resource = "https://api.powerapps.com"
        };

        token.IsExpired(bufferMinutes: 5).Should().BeTrue();
    }

    [Fact]
    public void IsExpired_CustomBuffer_UsesBuffer()
    {
        var token = new PowerPlatformToken
        {
            AccessToken = "test-token",
            ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(3),
            Resource = "https://api.powerapps.com"
        };

        // With 2-minute buffer, 3-minute expiration should not be expired
        token.IsExpired(bufferMinutes: 2).Should().BeFalse();
    }

    [Fact]
    public void Properties_AreSet()
    {
        var expiresOn = DateTimeOffset.UtcNow.AddHours(1);
        var token = new PowerPlatformToken
        {
            AccessToken = "test-token",
            ExpiresOn = expiresOn,
            Resource = "https://api.powerapps.com",
            Identity = "user@example.com"
        };

        token.AccessToken.Should().Be("test-token");
        token.ExpiresOn.Should().Be(expiresOn);
        token.Resource.Should().Be("https://api.powerapps.com");
        token.Identity.Should().Be("user@example.com");
    }

    [Fact]
    public void Identity_CanBeNull()
    {
        var token = new PowerPlatformToken
        {
            AccessToken = "test-token",
            ExpiresOn = DateTimeOffset.UtcNow.AddHours(1),
            Resource = "https://api.powerapps.com"
        };

        token.Identity.Should().BeNull();
    }

    [Fact]
    public async Task FromProfileAsync_CertificateFile_UsesTheCertificateAndItsStoredPassword()
    {
        using var file = new TemporaryPfx("pfx-password");
        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(
            CertificateFileProfile(file.Path), StoreWith(new StoredCredential { ApplicationId = "app-id", CertificatePassword = "pfx-password" }));

        provider.ClientCredential.Should().BeOfType<ClientCertificateCredential>();
    }

    [Fact]
    public async Task FromProfileAsync_CertificateFile_WrongPassword_FailsWhenATokenIsRequested()
    {
        using var file = new TemporaryPfx("pfx-password");
        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(
            CertificateFileProfile(file.Path), StoreWith(new StoredCredential { ApplicationId = "app-id", CertificatePassword = "wrong" }));

        var act = () => provider.GetTokenForResourceAsync("https://example.crm.dynamics.com");

        await act.Should().ThrowAsync<AuthenticationException>().WithMessage("Failed to load certificate*");
    }

    [Fact]
    public async Task FromProfileAsync_CertificateFile_OpensTheFileOnlyWhenATokenIsRequested()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pfx");

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(CertificateFileProfile(missing), StoreWith(null));
        var act = () => provider.GetTokenForResourceAsync("https://example.crm.dynamics.com");

        await act.Should().ThrowAsync<AuthenticationException>().WithMessage($"Certificate file not found: {missing}");
    }

    [WindowsFact]
    public async Task FromProfileAsync_CertificateStore_LooksUpTheProfilesThumbprint()
    {
        var profile = new AuthProfile
        {
            Name = "test",
            AuthMethod = AuthMethod.CertificateStore,
            ApplicationId = "app-id",
            TenantId = "tenant-id",
            CertificateThumbprint = "0000000000000000000000000000000000000000"
        };

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(profile, StoreWith(null));
        var act = () => provider.GetTokenForResourceAsync("https://example.crm.dynamics.com");

        await act.Should().ThrowAsync<AuthenticationException>()
            .WithMessage($"*{profile.CertificateThumbprint}*not found in CurrentUser*My store*");
    }

    [Fact]
    public async Task FromProfileAsync_ClientSecret_ReadsTheSecretFromTheStore()
    {
        var profile = new AuthProfile
        {
            Name = "test", AuthMethod = AuthMethod.ClientSecret, ApplicationId = "app-id", TenantId = "tenant-id"
        };

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(
            profile, StoreWith(new StoredCredential { ApplicationId = "app-id", ClientSecret = "secret" }));
        var withoutSecret = () => PowerPlatformTokenProvider.FromProfileAsync(profile, StoreWith(null));

        provider.ClientCredential.Should().BeOfType<ClientSecretCredential>();
        await withoutSecret.Should().ThrowAsync<AuthenticationException>().WithMessage("Client secret not found*");
    }

    [Fact]
    public void FromProfile_CertificateFile_PointsToTheOverloadThatReadsThePassword()
    {
        var act = () => PowerPlatformTokenProvider.FromProfile(CertificateFileProfile("cert.pfx"));

        act.Should().Throw<AuthenticationException>().WithMessage("*Use FromProfileAsync()*");
    }

    private static AuthProfile CertificateFileProfile(string path) => new()
    {
        Name = "test",
        AuthMethod = AuthMethod.CertificateFile,
        ApplicationId = "app-id",
        TenantId = "tenant-id",
        CertificatePath = path
    };

    private static ISecureCredentialStore StoreWith(StoredCredential? credential)
    {
        var store = new Mock<ISecureCredentialStore>();
        store.Setup(s => s.GetAsync("app-id", It.IsAny<CancellationToken>())).ReturnsAsync(credential);
        return store.Object;
    }

    private sealed class TemporaryPfx : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid() + ".pfx");

        public TemporaryPfx(string password)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=ppds-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(Path, certificate.Export(X509ContentType.Pfx, password));
        }

        public void Dispose() => File.Delete(Path);
    }
}
