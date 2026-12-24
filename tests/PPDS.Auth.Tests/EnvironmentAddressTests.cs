using System.Text.Json;
using FluentAssertions;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using Xunit;

namespace PPDS.Auth.Tests;

/// <summary>PPDS reaches an environment over https, whichever way its address is typed or saved.</summary>
[Trait("Category", "Unit")]
[Collection("AuthenticationOutput")]
public sealed class EnvironmentAddressTests : IDisposable
{
    private readonly List<string> _notices = [];

    public EnvironmentAddressTests()
    {
        EnvironmentAddress.ResetAnnounced();
        AuthenticationOutput.Writer = _notices.Add;
    }

    public void Dispose() => AuthenticationOutput.Reset();

    [Theory]
    [InlineData("http://org.crm.dynamics.com", "https://org.crm.dynamics.com")]
    [InlineData("HTTP://Org.crm.dynamics.com/", "https://org.crm.dynamics.com/")]
    [InlineData(" http://org.crm.dynamics.com ", "https://org.crm.dynamics.com")]
    [InlineData("http://org.crm.dynamics.com:80/", "https://org.crm.dynamics.com/")]
    [InlineData("http://org.crm.dynamics.com:443", "https://org.crm.dynamics.com")]
    [InlineData("http://org.crm.dynamics.com:8080", "https://org.crm.dynamics.com:8080")]
    [InlineData("http:\\\\org.crm.dynamics.com", "https://org.crm.dynamics.com")]
    [InlineData("http://crm-server/contoso/", "https://crm-server/contoso/")]
    [InlineData("http://localhost.example.com", "https://localhost.example.com")]
    // Unchanged: https, loopback, and what is no address.
    [InlineData("https://Org.crm.dynamics.com/", "https://Org.crm.dynamics.com/")]
    [InlineData("http://localhost:5555/org", "http://localhost:5555/org")]
    [InlineData("http://127.0.0.1", "http://127.0.0.1")]
    [InlineData("http://[::1]:8080/", "http://[::1]:8080/")]
    [InlineData("Contoso Dev", "Contoso Dev")]
    [InlineData("", "")]
    public void Secure_UsesHttpsExceptForLoopback(string address, string expected)
        => EnvironmentAddress.Secure(address).Should().Be(expected);

    [Fact]
    public void Accept_SaysOnceWhatIsUsedInstead()
    {
        EnvironmentAddress.Accept("http://org.crm.dynamics.com").Should().Be("https://org.crm.dynamics.com");
        EnvironmentAddress.Accept("http://org.crm.dynamics.com/");
        EnvironmentAddress.Accept("https://other.crm.dynamics.com");

        _notices.Should().ContainSingle().Which.Should().Contain("PPDS uses https://org.crm.dynamics.com instead of the http address");
    }

    [Fact]
    public void ASavedHttpAddress_IsReadAndSavedAsHttps_AndAnnouncedForItsProfile()
    {
        var saved = JsonSerializer.Deserialize<EnvironmentInfo>("""{ "url": "http://org.crm.dynamics.com", "displayName": "Org" }""")!;

        saved.Url.Should().Be("https://org.crm.dynamics.com");
        JsonSerializer.Serialize(saved).Should().Contain("\"https://org.crm.dynamics.com\"").And.NotContain("http://");
        EnvironmentAddress.AnnounceSaved(saved.Clone(), "dev");
        EnvironmentAddress.AnnounceSaved(EnvironmentInfo.Create("https://b.crm.dynamics.com", "B"), "other");
        _notices.Should().ContainSingle().Which.Should().Contain("'dev'").And.Contain("https://org.crm.dynamics.com");
    }

    [Fact]
    public void ATypedHttpAddress_FindsTheDiscoveredEnvironment()
    {
        var environments = new[] { new DiscoveredEnvironment { Id = Guid.NewGuid(), FriendlyName = "Org", ApiUrl = "https://org.crm.dynamics.com" } };

        EnvironmentResolver.Resolve(environments, "http://org.crm.dynamics.com/").Should().BeSameAs(environments[0]);
    }
}
