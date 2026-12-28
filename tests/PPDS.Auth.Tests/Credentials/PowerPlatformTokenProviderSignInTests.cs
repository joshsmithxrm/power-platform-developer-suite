using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using FluentAssertions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

/// <summary>
/// SQL queries and API requests need a token from <see cref="PowerPlatformTokenProvider"/>, so it must accept every way
/// a profile can sign in (#2363). These sign-ins depend on environment variables, which each test sets and restores.
/// </summary>
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class PowerPlatformTokenProviderSignInTests : IDisposable
{
    private const string Resource = "https://example.crm.dynamics.com";

    private readonly Dictionary<string, string?> _original = [];

    public PowerPlatformTokenProviderSignInTests()
    {
        foreach (var name in new[]
        {
            CredentialProviderFactory.SpnSecretEnvVar, CredentialProviderFactory.TestClientSecretEnvVar,
            "ACTIONS_ID_TOKEN_REQUEST_URL", "ACTIONS_ID_TOKEN_REQUEST_TOKEN",
            "SYSTEM_OIDCREQUESTURI", "SYSTEM_ACCESSTOKEN", "AZURESUBSCRIPTION_SERVICE_CONNECTION_ID"
        })
        {
            _original[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _original)
            Environment.SetEnvironmentVariable(name, value);
    }

    public static TheoryData<AuthMethod> EveryMethod => new(Enum.GetValues<AuthMethod>());

    [Theory]
    [MemberData(nameof(EveryMethod))]
    public async Task EverySignInMethod_IsAccepted(AuthMethod method)
    {
        if (method == AuthMethod.CertificateStore && !OperatingSystem.IsWindows())
            return;

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(Profile(method), Store());

        provider.Should().NotBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("app-id")]
    public async Task ManagedIdentity_UsesTheManagedIdentity(string? applicationId)
    {
        var profile = Profile(AuthMethod.ManagedIdentity);
        profile.ApplicationId = applicationId;

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(profile, Store());

        provider.ClientCredential.Should().BeOfType<ManagedIdentityCredential>();
    }

    [Fact]
    public async Task GitHub_UsesTheWorkflowsToken_AndSaysWhenThereIsNoWorkflow()
    {
        using var outside = await PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.GitHubFederated), Store());
        var act = () => outside.GetTokenForResourceAsync(Resource);
        await act.Should().ThrowAsync<AuthenticationException>().WithMessage("GitHub Actions OIDC environment not detected*");

        Environment.SetEnvironmentVariable("ACTIONS_ID_TOKEN_REQUEST_URL", "https://fixture.example.test/token?a=b");
        Environment.SetEnvironmentVariable("ACTIONS_ID_TOKEN_REQUEST_TOKEN", "fixture-token");
        using var inside = await PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.GitHubFederated), Store());
        inside.ClientCredential.Should().BeOfType<ClientAssertionCredential>();
    }

    [Fact]
    public async Task AzureDevOps_SignsItsRequestWithThePipelinesAccessToken()
    {
        Environment.SetEnvironmentVariable("SYSTEM_OIDCREQUESTURI", "https://fixture.example.test/oidc");
        Environment.SetEnvironmentVariable("SYSTEM_ACCESSTOKEN", "fixture-access-token");
        Environment.SetEnvironmentVariable("AZURESUBSCRIPTION_SERVICE_CONNECTION_ID", "fixture-connection");

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.AzureDevOpsFederated), Store());

        var credential = provider.ClientCredential.Should().BeOfType<AzurePipelinesCredential>().Subject;
        typeof(AzurePipelinesCredential)
            .GetProperty("SystemAccessToken", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetValue(credential).Should().Be("fixture-access-token");

        var refused = new AuthenticationFailedException("OIDC token not found in response.");
        SignInFailure.Describe(refused, credential).Should().StartWith(refused.Message).And.Contain("SYSTEM_ACCESSTOKEN");
        SignInFailure.Describe(refused).Should().Be(refused.Message);
    }

    [Theory]
    [InlineData("SYSTEM_OIDCREQUESTURI")]
    [InlineData("SYSTEM_ACCESSTOKEN")]
    [InlineData(null)]
    public async Task AzureDevOps_NeedsBothPipelineVariables(string? onlyThisOne)
    {
        if (onlyThisOne != null)
            Environment.SetEnvironmentVariable(onlyThisOne, "https://fixture.example.test");

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.AzureDevOpsFederated), Store());
        var act = () => provider.GetTokenForResourceAsync(Resource);

        await act.Should().ThrowAsync<AuthenticationException>().WithMessage("Azure DevOps pipeline environment not detected*");
    }

    [Fact]
    public async Task AzureDevOps_NamesTheMissingServiceConnection()
    {
        Environment.SetEnvironmentVariable("SYSTEM_OIDCREQUESTURI", "https://fixture.example.test/oidc");
        Environment.SetEnvironmentVariable("SYSTEM_ACCESSTOKEN", "fixture-access-token");

        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.AzureDevOpsFederated), Store());
        var act = () => provider.GetTokenForResourceAsync(Resource);

        await act.Should().ThrowAsync<AuthenticationException>().WithMessage("AZURESUBSCRIPTION_SERVICE_CONNECTION_ID is not set*");
    }

    /// <summary>Azure.Identity's own message ends at "authentication failed:", so this runs the real library.</summary>
    [Fact]
    public async Task ARefusedClientSecret_SaysWhy()
    {
        using var client = new HttpClient(new RefusingSignInServer());
        var credential = new ClientSecretCredential("11111111-1111-1111-1111-111111111111", "app-id", "wrong-secret", new ClientSecretCredentialOptions
        {
            DisableInstanceDiscovery = true,
            Transport = new HttpClientTransport(client),
            Retry = { MaxRetries = 0 }
        });
        using var provider = new PowerPlatformTokenProvider(Profile(AuthMethod.ClientSecret), null, () => credential);

        var failure = (await FluentActions.Awaiting(() => provider.GetTokenForResourceAsync(Resource)).Should().ThrowAsync<AuthenticationException>()).Which;

        failure.Message.Should().EndWith("authentication failed: AADSTS7000215: Invalid client secret provided.").And.NotContain("wrong-secret");
    }

    private sealed class RefusingSignInServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string tenant = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111";
            var isDiscovery = request.RequestUri!.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal);
            var body = isDiscovery
                ? $$"""{"issuer":"{{tenant}}/v2.0","authorization_endpoint":"{{tenant}}/oauth2/v2.0/authorize","token_endpoint":"{{tenant}}/oauth2/v2.0/token"}"""
                : """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided."}""";
            return Task.FromResult(new HttpResponseMessage(isDiscovery ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task UsernamePassword_ReadsThePasswordByUserName()
    {
        using var provider = await PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.UsernamePassword), Store());
        var withoutPassword = () => PowerPlatformTokenProvider.FromProfileAsync(Profile(AuthMethod.UsernamePassword), Mock.Of<ISecureCredentialStore>());

        provider.ClientCredential.Should().NotBeNull();
        await withoutPassword.Should().ThrowAsync<AuthenticationException>().WithMessage("No password found*");
    }

    [Fact]
    public async Task ClientSecret_ComesFromTheCaller_ThenTheEnvironmentVariable_ThenTheStore()
    {
        var empty = Mock.Of<ISecureCredentialStore>();
        var profile = Profile(AuthMethod.ClientSecret);

        var nowhere = () => PowerPlatformTokenProvider.FromProfileAsync(profile, empty);
        await nowhere.Should().ThrowAsync<AuthenticationException>().WithMessage("Client secret not found*");

        using var stored = await PowerPlatformTokenProvider.FromProfileAsync(profile, Store());
        SecretOf(stored).Should().Be("stored-secret");

        Environment.SetEnvironmentVariable(CredentialProviderFactory.SpnSecretEnvVar, "variable-secret");
        using var variable = await PowerPlatformTokenProvider.FromProfileAsync(profile, Store());
        SecretOf(variable).Should().Be("variable-secret");

        using var given = await PowerPlatformTokenProvider.FromProfileAsync(profile, Store(), "given-secret");
        SecretOf(given).Should().Be("given-secret");
    }

    [Fact]
    public async Task UserNameWithPassword_SignsInAgain_OnlyForAnotherResourceOrAnExpiringToken()
    {
        var signIns = new List<string>();
        var minutesLeft = 60;
        var credential = new UsernamePasswordCredentialProvider.PasswordCredential((scopes, _) =>
        {
            signIns.Add(scopes[0]);
            return Task.FromResult(new AccessToken($"token-{signIns.Count}", DateTimeOffset.UtcNow.AddMinutes(minutesLeft)));
        });

        (await TokenFor("a")).Should().Be("token-1");
        (await TokenFor("a")).Should().Be("token-1");
        minutesLeft = 4;
        (await TokenFor("b")).Should().Be("token-2", "a token is only good for its own resource");
        (await TokenFor("b")).Should().Be("token-3", "the last one was about to expire");
        signIns.Should().Equal("a", "b", "b");

        async Task<string> TokenFor(string scope) =>
            (await credential.GetTokenAsync(new TokenRequestContext([scope]), CancellationToken.None)).Token;
    }

    /// <summary>Discovery and the connection that follows it must sign in with the same secret.</summary>
    [Fact]
    public async Task EnvironmentDiscovery_AlsoTakesTheEnvironmentVariableBeforeTheStore()
    {
        var store = new Mock<ISecureCredentialStore>();
        store.Setup(s => s.GetAsync("app-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredCredential { ApplicationId = "app-id", ClientSecret = "stored-secret" });

        using (await BapEnvironmentService.FromProfileAsync(Profile(AuthMethod.ClientSecret), store.Object))
            store.Verify(s => s.GetAsync("app-id", It.IsAny<CancellationToken>()), Times.Once);

        Environment.SetEnvironmentVariable(CredentialProviderFactory.SpnSecretEnvVar, "variable-secret");
        using (await BapEnvironmentService.FromProfileAsync(Profile(AuthMethod.ClientSecret), store.Object))
            store.Verify(s => s.GetAsync("app-id", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static object? SecretOf(PowerPlatformTokenProvider provider) => typeof(PowerPlatformTokenProvider)
        .GetField("_clientSecret", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(provider);

    private static AuthProfile Profile(AuthMethod method) => new()
    {
        Name = "test",
        AuthMethod = method,
        ApplicationId = "app-id",
        TenantId = "tenant-id",
        Username = "user@example.com",
        CertificatePath = "not-opened.pfx",
        CertificateThumbprint = "0000000000000000000000000000000000000000"
    };

    private static ISecureCredentialStore Store()
    {
        var store = new Mock<ISecureCredentialStore>();
        store.Setup(s => s.GetAsync("app-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredCredential { ApplicationId = "app-id", ClientSecret = "stored-secret" });
        store.Setup(s => s.GetAsync("user@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredCredential { ApplicationId = "user@example.com", Password = "stored-password" });
        return store.Object;
    }
}
