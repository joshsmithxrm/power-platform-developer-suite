using PPDS.Cli.Infrastructure.Errors;
using FluentAssertions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// Unit tests for <see cref="McpToolContext"/>.
/// </summary>
public sealed class McpToolContextTests
{
    #region Constructor Tests

    [Fact]
    public void Constructor_NullProfileStore_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new McpToolContext(
            null!,
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("profileStore");
    }

    [Fact]
    public void Constructor_NullCredentialStore_ThrowsArgumentNullException()
    {
        // Act
        var act = () => new McpToolContext(
            new ProfileStore(),
            null!,
            new McpSessionOptions());

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("credentialStore");
    }

    [Fact]
    public void Constructor_NullLoggerFactory_UsesNullLoggerFactory()
    {
        // Arrange

        // Act - should not throw even with null logger factory
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions(),
            loggerFactory: null);

        // Assert
        context.Should().NotBeNull();
    }

    #endregion

    #region GetActiveProfileAsync Tests

    [Fact(Skip = "Requires no profiles.json to exist - tested via integration tests")]
    public async Task GetActiveProfileAsync_NoProfilesFile_Throws()
    {
        // This test requires no ~/.ppds/profiles.json to exist.
        // In development environments with profiles, this test is skipped.
        // Coverage provided by PPDS.LiveTests when run in clean CI environment.
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());

        // Act
        Func<Task> act = () => context.GetActiveProfileAsync();

        // Assert - should throw because no active profile
        await act.Should().ThrowAsync<PpdsException>()
            .WithMessage("*No active profile*");
    }

    #endregion

    #region Session Options Tests

    [Fact]
    public void ValidateEnvironmentSwitch_NoAllowlistConfigured_Throws()
    {
        // Arrange - empty allowlist means switching is disabled
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());

        // Act
        var act = () => context.ValidateEnvironmentSwitch("https://org.crm.dynamics.com");

        // Assert
        act.Should().Throw<PpdsException>()
            .WithMessage("*may not switch*without --allowed-env*");
    }

    [Fact]
    public void ValidateEnvironmentSwitch_UrlNotInAllowlist_Throws()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://dev.crm.dynamics.com",
                "https://test.crm.dynamics.com"
            }
        };
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            options);

        // Act
        var act = () => context.ValidateEnvironmentSwitch("https://prod.crm.dynamics.com");

        // Assert
        act.Should().Throw<PpdsException>()
            .WithMessage("*may not switch*It may switch to: https://dev.crm.dynamics.com, https://test.crm.dynamics.com.*");
    }

    [Fact]
    public void ValidateEnvironmentSwitch_UrlInAllowlist_Succeeds()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://dev.crm.dynamics.com",
                "https://test.crm.dynamics.com"
            }
        };
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            options);

        // Act
        var act = () => context.ValidateEnvironmentSwitch("https://dev.crm.dynamics.com");

        // Assert - should not throw
        act.Should().NotThrow();
    }

    [Fact]
    public void EnvironmentUrlOverride_DefaultOptions_ReturnsNull()
    {
        // Arrange
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());

        // Act & Assert
        context.EnvironmentUrlOverride.Should().BeNull();
    }

    [Fact]
    public void EnvironmentUrlOverride_WithEnvironmentConfigured_ReturnsUrl()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            Environment = "https://prod.crm.dynamics.com"
        };
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            options);

        // Act & Assert
        context.EnvironmentUrlOverride.Should().Be("https://prod.crm.dynamics.com");
    }

    #endregion

    #region CreateServiceProviderAsync Tests

    [Fact(Skip = "Requires no profiles.json to exist - tested via integration tests")]
    public async Task CreateServiceProviderAsync_NoActiveProfile_Throws()
    {
        // This test requires no ~/.ppds/profiles.json to exist.
        // In development environments with profiles, this test is skipped.
        var context = new McpToolContext(
            new ProfileStore(),
            new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions());

        // Act
        Func<Task> act = () => context.CreateServiceProviderAsync();

        // Assert
        await act.Should().ThrowAsync<PpdsException>()
            .WithMessage("*No active profile*");
    }

    #endregion
}
