using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Query;
using Xunit;

namespace PPDS.Cli.Tests.Services.Query;

/// <summary>SQL needs a token of its own, which PPDS cannot get for every way to sign in. It then says what works.</summary>
[Trait("Category", "Unit")]
public class TdsQueryExecutorFactoryTests
{
    private const string Url = "https://fixture.example.test";

    private static AuthProfile Profile(AuthMethod method) => new()
    {
        Index = 1,
        Name = "fixture",
        AuthMethod = method,
        ApplicationId = "00000000-0000-0000-0000-000000000002",
        TenantId = "00000000-0000-0000-0000-000000000001",
    };

    private static ISecureCredentialStore Store(string? secret)
    {
        var store = new Mock<ISecureCredentialStore>();
        store.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(secret == null ? null : new StoredCredential { ApplicationId = "00000000-0000-0000-0000-000000000002", ClientSecret = secret });
        return store.Object;
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser)]
    [InlineData(AuthMethod.DeviceCode)]
    [InlineData(AuthMethod.ClientSecret)]
    public void ASupportedSignIn_IsAccepted(AuthMethod method) =>
        Assert.NotNull(TdsQueryExecutorFactory.Create(Profile(method), Url, Store("fixture-value")));

    [Theory]
    [InlineData(AuthMethod.CertificateFile)]
    [InlineData(AuthMethod.CertificateStore)]
    [InlineData(AuthMethod.ManagedIdentity)]
    [InlineData(AuthMethod.GitHubFederated)]
    [InlineData(AuthMethod.AzureDevOpsFederated)]
    [InlineData(AuthMethod.UsernamePassword)]
    public void AnotherSignIn_IsRefusedByName_AndPointsToFetchXml(AuthMethod method)
    {
        var ex = Assert.Throws<AuthenticationException>(() => TdsQueryExecutorFactory.Create(Profile(method), Url, Store("fixture-value")));

        Assert.Contains(method.ToString(), ex.Message);
        Assert.Contains("FetchXML queries work with every profile", ex.Message);
    }

    [Fact]
    public void ASecretThatIsNotSaved_IsRefused_AndPointsToFetchXml()
    {
        var ex = Assert.Throws<AuthenticationException>(() => TdsQueryExecutorFactory.Create(Profile(AuthMethod.ClientSecret), Url, Store(null)));

        Assert.Contains("not saved in the profile", ex.Message);
        Assert.Contains("FetchXML queries work with every profile", ex.Message);
    }
}
