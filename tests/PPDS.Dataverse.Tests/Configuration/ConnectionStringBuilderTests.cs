using System;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Dataverse.Tests.Configuration;

/// <summary>
/// Tests for ConnectionStringBuilder.
/// </summary>
public class ConnectionStringBuilderTests
{
    [Theory]
    [InlineData(DataverseAuthType.ClientSecret, "http://contoso.crm.dynamics.com", "https://contoso.crm.dynamics.com")]
    [InlineData(DataverseAuthType.Certificate, "http://contoso.crm.dynamics.com/", "https://contoso.crm.dynamics.com/")]
    [InlineData(DataverseAuthType.OAuth, "HTTP://contoso.crm.dynamics.com:80", "https://contoso.crm.dynamics.com")]
    [InlineData(DataverseAuthType.ClientSecret, "http://localhost:5555", "http://localhost:5555")]
    [InlineData(DataverseAuthType.ClientSecret, "https://Contoso.crm.dynamics.com", "https://Contoso.crm.dynamics.com")]
    public void Build_UsesHttps_ExceptForLoopback(DataverseAuthType authType, string configured, string used)
    {
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = authType,
            Url = configured,
            ClientId = "12345678-1234-1234-1234-123456789012",
            CertificateThumbprint = "ABC123",
            RedirectUri = "http://localhost:8080"
        };

        var result = ConnectionStringBuilder.Build(connection, resolvedSecret: "my-secret");

        result.Split(';').Should().Contain($"Url={used}");
        connection.Url.Should().Be(configured);
    }

    #region ClientSecret Authentication Tests

    [Fact]
    public void Build_ClientSecret_CreatesValidConnectionString()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.ClientSecret,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012"
        };

        // Act
        var result = ConnectionStringBuilder.Build(connection, resolvedSecret: "my-secret");

        // Assert
        result.Should().Contain("AuthType=ClientSecret");
        result.Should().Contain("Url=https://contoso.crm.dynamics.com");
        result.Should().Contain("ClientId=12345678-1234-1234-1234-123456789012");
        result.Should().Contain("ClientSecret=my-secret");
    }

    [Fact]
    public void Build_ClientSecret_IncludesTenantId()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.ClientSecret,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012",
            TenantId = "87654321-4321-4321-4321-210987654321"
        };

        // Act
        var result = ConnectionStringBuilder.Build(connection, resolvedSecret: "my-secret");

        // Assert
        result.Should().Contain("TenantId=87654321-4321-4321-4321-210987654321");
    }

    [Fact]
    public void Build_ClientSecret_ThrowsOnMissingUrl()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.ClientSecret,
            ClientId = "12345678-1234-1234-1234-123456789012"
        };

        // Act & Assert
        var act = () => ConnectionStringBuilder.Build(connection, resolvedSecret: "my-secret");
        act.Should().Throw<ConfigurationException>()
            .Where(ex => ex.Message.Contains("Url"));
    }

    [Fact]
    public void Build_ClientSecret_ThrowsOnMissingClientId()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.ClientSecret,
            Url = "https://contoso.crm.dynamics.com"
        };

        // Act & Assert
        var act = () => ConnectionStringBuilder.Build(connection, resolvedSecret: "my-secret");
        act.Should().Throw<ConfigurationException>()
            .Where(ex => ex.Message.Contains("ClientId"));
    }

    [Fact]
    public void Build_ClientSecret_ThrowsOnMissingSecret()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.ClientSecret,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012"
        };

        // Act & Assert
        var act = () => ConnectionStringBuilder.Build(connection, resolvedSecret: null);
        act.Should().Throw<ConfigurationException>()
            .Where(ex => ex.Message.Contains("ClientSecret"));
    }

    #endregion

    #region Certificate Authentication Tests

    [Fact]
    public void Build_Certificate_CreatesValidConnectionString()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.Certificate,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012",
            CertificateThumbprint = "1234567890ABCDEF"
        };

        // Act
        var result = ConnectionStringBuilder.Build(connection);

        // Assert
        result.Should().Contain("AuthType=Certificate");
        result.Should().Contain("Url=https://contoso.crm.dynamics.com");
        result.Should().Contain("ClientId=12345678-1234-1234-1234-123456789012");
        result.Should().Contain("Thumbprint=1234567890ABCDEF");
    }

    [Fact]
    public void Build_Certificate_IncludesStoreInfo()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.Certificate,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012",
            CertificateThumbprint = "1234567890ABCDEF",
            CertificateStoreName = "Root",
            CertificateStoreLocation = "LocalMachine"
        };

        // Act
        var result = ConnectionStringBuilder.Build(connection);

        // Assert
        result.Should().Contain("StoreName=Root");
        result.Should().Contain("StoreLocation=LocalMachine");
    }

    [Fact]
    public void Build_Certificate_ThrowsOnMissingThumbprint()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.Certificate,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012"
        };

        // Act & Assert
        var act = () => ConnectionStringBuilder.Build(connection);
        act.Should().Throw<ConfigurationException>()
            .Where(ex => ex.Message.Contains("CertificateThumbprint"));
    }

    #endregion

    #region OAuth Authentication Tests

    [Fact]
    public void Build_OAuth_CreatesValidConnectionString()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.OAuth,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012",
            RedirectUri = "http://localhost:8080"
        };

        // Act
        var result = ConnectionStringBuilder.Build(connection);

        // Assert
        result.Should().Contain("AuthType=OAuth");
        result.Should().Contain("Url=https://contoso.crm.dynamics.com");
        result.Should().Contain("ClientId=12345678-1234-1234-1234-123456789012");
        result.Should().Contain("RedirectUri=http://localhost:8080");
    }

    [Theory]
    [InlineData(OAuthLoginPrompt.Auto, "Auto")]
    [InlineData(OAuthLoginPrompt.Always, "Always")]
    [InlineData(OAuthLoginPrompt.Never, "Never")]
    [InlineData(OAuthLoginPrompt.SelectAccount, "SelectAccount")]
    public void Build_OAuth_IncludesLoginPrompt(OAuthLoginPrompt prompt, string expected)
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.OAuth,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012",
            RedirectUri = "http://localhost:8080",
            LoginPrompt = prompt
        };

        // Act
        var result = ConnectionStringBuilder.Build(connection);

        // Assert
        result.Should().Contain($"LoginPrompt={expected}");
    }

    [Fact]
    public void Build_OAuth_ThrowsOnMissingRedirectUri()
    {
        // Arrange
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = DataverseAuthType.OAuth,
            Url = "https://contoso.crm.dynamics.com",
            ClientId = "12345678-1234-1234-1234-123456789012"
        };

        // Act & Assert
        var act = () => ConnectionStringBuilder.Build(connection);
        act.Should().Throw<ConfigurationException>()
            .Where(ex => ex.Message.Contains("RedirectUri"));
    }

    #endregion

    #region Authentication Type Tests

    /// <summary>
    /// The Dataverse client refuses a connection string whose AuthType it does not know, before it connects (#2500).
    /// </summary>
    [Fact]
    public void Build_WritesOnlyAuthTypesThatTheDataverseClientKnows()
    {
        foreach (var authType in Enum.GetValues<DataverseAuthType>())
        {
            var connection = new DataverseConnection
            {
                Name = "Test",
                AuthType = authType,
                Url = "https://contoso.crm.dynamics.com",
                ClientId = "12345678-1234-1234-1234-123456789012",
                CertificateThumbprint = "ABC123",
                RedirectUri = "http://localhost:8080"
            };

            var written = ConnectionStringBuilder.Build(connection, "secret").Split(';')[0];

            Enum.GetNames<AuthenticationType>().Should().Contain(written.Replace("AuthType=", string.Empty));
        }
    }

    [Fact]
    public void Build_ThrowsOnUnknownAuthType()
    {
        var connection = new DataverseConnection
        {
            Name = "Test",
            AuthType = (DataverseAuthType)3, // was ManagedIdentity in 1.x
            Url = "https://contoso.crm.dynamics.com"
        };

        var act = () => ConnectionStringBuilder.Build(connection);
        act.Should().Throw<ConfigurationException>().WithMessage("*Unknown authentication type: 3*");
    }

    #endregion

    #region Null Connection Tests

    [Fact]
    public void Build_ThrowsOnNullConnection()
    {
        // Act & Assert
        var act = () => ConnectionStringBuilder.Build(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    #endregion
}
