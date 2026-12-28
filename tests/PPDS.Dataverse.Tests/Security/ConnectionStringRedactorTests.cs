using PPDS.Dataverse.Security;
using Xunit;

namespace PPDS.Dataverse.Tests.Security;

public class ConnectionStringRedactorTests
{
    [Theory]
    [InlineData("{\"client_secret\":\"hidden-1\",\"scope\":\"x\"}", "{\"client_secret\":\"***REDACTED***\",\"scope\":\"x\"}")]
    [InlineData("{\"Password\" : \"hid\\\"den\", \"a\":1}", "{\"Password\" : \"***REDACTED***\", \"a\":1}")]
    [InlineData("body: {\\\"access_token\\\":\\\"hidden\\\",\\\"b\\\":2}", "body: {\\\"access_token\\\":\\\"***REDACTED***\\\",\\\"b\\\":2}")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuvwxyz was refused", "Authorization: Bearer ***REDACTED*** was refused")]
    [InlineData("got eyJhbGciOiJub25lIn0.eyJzdWIiOiJ0ZXN0In0.c2ln, expired", "got ***REDACTED***, expired")]
    [InlineData(@"{""m"":""{\u0022client_secret\u0022:\u0022hidden\u0022,\u0022b\u0022:2}""}", @"{""m"":""{\u0022client_secret\u0022:\u0022***REDACTED***\u0022,\u0022b\u0022:2}""}")]
    [InlineData(@"{\""password\"":\""hid\\\""den\"",\""b\"":2}", @"{\""password\"":\""***REDACTED***\"",\""b\"":2}")]
    [InlineData(@"failed\nBearer abcdefghijklmnopqrstuvwxyz", @"failed\nBearer ***REDACTED***")]
    [InlineData(@"got \u0022eyJhbGciOiJub25lIn0.eyJzdWIiOiJ0ZXN0In0.c2ln\u0022", @"got \u0022***REDACTED***\u0022")]
    public void Redact_HidesSecretsInJsonAndTokens(string message, string expected)
    {
        Assert.Equal(expected, ConnectionStringRedactor.RedactExceptionMessage(message));
        Assert.Equal(expected, ConnectionStringRedactor.Redact(message));
        Assert.True(ConnectionStringRedactor.ContainsSensitiveData(message));
    }

    [Theory]
    [InlineData("{\"primaryKey\":\"accountid\",\"PublicKeyToken\":\"31bf3856ad364e35\",\"nextPageToken\":\"p2\"}")]
    [InlineData("Bearer authentication is required")]
    [InlineData("Bearer authorization_uri=https://login.microsoftonline.com/t/oauth2/authorize, resource_id=https://org.crm.dynamics.com/")]
    public void Redact_KeepsJsonAndTextThatHoldNoSecret(string message)
        => Assert.Equal(message, ConnectionStringRedactor.RedactExceptionMessage(message));

    [Fact]
    public void Redact_WithClientSecret_RedactsValue()
    {
        var connectionString = "AuthType=ClientSecret;Url=https://org.crm.dynamics.com;ClientId=abc;ClientSecret=supersecret123";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Contains("ClientSecret=***REDACTED***", result);
        Assert.DoesNotContain("supersecret123", result);
    }

    [Fact]
    public void Redact_WithPassword_RedactsValue()
    {
        var connectionString = "Server=myserver;Database=mydb;User=admin;Password=secret123";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Contains("Password=***REDACTED***", result);
        Assert.DoesNotContain("secret123", result);
    }

    [Fact]
    public void Redact_WithMultipleSecrets_RedactsAll()
    {
        var connectionString = "ClientSecret=secret1;Password=secret2;ApiKey=secret3";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Contains("ClientSecret=***REDACTED***", result);
        Assert.Contains("Password=***REDACTED***", result);
        Assert.Contains("ApiKey=***REDACTED***", result);
        Assert.DoesNotContain("secret1", result);
        Assert.DoesNotContain("secret2", result);
        Assert.DoesNotContain("secret3", result);
    }

    [Fact]
    public void Redact_PreservesNonSensitiveValues()
    {
        var connectionString = "AuthType=ClientSecret;Url=https://org.crm.dynamics.com;ClientId=abc;ClientSecret=supersecret";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Contains("AuthType=ClientSecret", result);
        Assert.Contains("Url=https://org.crm.dynamics.com", result);
        Assert.Contains("ClientId=abc", result);
    }

    [Fact]
    public void Redact_IsCaseInsensitive()
    {
        var connectionString = "clientsecret=secret1;PASSWORD=secret2;ApiKey=secret3";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.DoesNotContain("secret1", result);
        Assert.DoesNotContain("secret2", result);
        Assert.DoesNotContain("secret3", result);
    }

    [Fact]
    public void Redact_WithNullInput_ReturnsEmptyString()
    {
        var result = ConnectionStringRedactor.Redact(null);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void Redact_WithEmptyInput_ReturnsEmptyString()
    {
        var result = ConnectionStringRedactor.Redact(string.Empty);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void Redact_WithNoSensitiveData_ReturnsOriginal()
    {
        var connectionString = "Server=myserver;Database=mydb;IntegratedSecurity=true";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Equal(connectionString, result);
    }

    [Fact]
    public void Redact_WithQuotedValue_RedactsQuotedContent()
    {
        var connectionString = "ClientSecret=\"super secret with spaces\"";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Contains("ClientSecret=***REDACTED***", result);
        Assert.DoesNotContain("super secret with spaces", result);
    }

    [Fact]
    public void RedactExceptionMessage_RedactsSensitiveData()
    {
        var message = "Connection failed with ClientSecret=abc123 for user";

        var result = ConnectionStringRedactor.RedactExceptionMessage(message);

        Assert.Contains("ClientSecret=***REDACTED***", result);
        Assert.DoesNotContain("abc123", result);
    }

    [Fact]
    public void ContainsSensitiveData_WithSecret_ReturnsTrue()
    {
        var connectionString = "Server=x;Password=secret";

        var result = ConnectionStringRedactor.ContainsSensitiveData(connectionString);

        Assert.True(result);
    }

    [Fact]
    public void ContainsSensitiveData_WithoutSecret_ReturnsFalse()
    {
        var connectionString = "Server=myserver;Database=mydb";

        var result = ConnectionStringRedactor.ContainsSensitiveData(connectionString);

        Assert.False(result);
    }

    // It is part of an assembly's full name, and what follows says what is wrong.
    [Theory]
    [InlineData("PublicKeyToken=31bf3856ad364e35")]
    [InlineData("publickeytoken = null")]
    public void PublicKeyToken_IsNotASecret(string token)
    {
        var text = $"Could not load 'Contoso.Shared, Version=1.0.0.0, {token}' or one of its dependencies.";

        Assert.Equal(text, ConnectionStringRedactor.RedactExceptionMessage(text));
        Assert.False(ConnectionStringRedactor.ContainsSensitiveData(text));
    }

    [Theory]
    [InlineData("Token=abc123", "Token=***REDACTED***")]
    [InlineData("PublicKeyToken=null, Token=abc123", "PublicKeyToken=null, Token=***REDACTED***")]
    [InlineData("PublicKeyToken=null, Password=abc123", "PublicKeyToken=null, Password=***REDACTED***")]
    [InlineData("MyPublicKeyToken=abc123", "MyPublicKeyToken=***REDACTED***")]
    [InlineData("PublicKeyAccessToken=abc123", "PublicKeyAccessToken=***REDACTED***")]
    public void OtherTokens_AreStillRedacted(string text, string expected)
        => Assert.Equal(expected, ConnectionStringRedactor.RedactExceptionMessage(text));

    [Theory]
    [InlineData("Token")]
    [InlineData("AccessToken")]
    [InlineData("RefreshToken")]
    [InlineData("SharedAccessKey")]
    [InlineData("AccountKey")]
    [InlineData("Credential")]
    [InlineData("Pwd")]
    [InlineData("Key")]
    [InlineData("Secret")]
    public void Redact_RedactsAllSensitiveKeyTypes(string keyName)
    {
        var connectionString = $"{keyName}=mysensitivevalue123";

        var result = ConnectionStringRedactor.Redact(connectionString);

        Assert.Contains($"{keyName}=***REDACTED***", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mysensitivevalue123", result);
    }
}
