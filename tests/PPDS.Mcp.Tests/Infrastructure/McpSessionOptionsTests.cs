using FluentAssertions;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// Unit tests for <see cref="McpSessionOptions"/>.
/// </summary>
public sealed class McpSessionOptionsTests
{
    #region Parse Tests

    [Fact]
    public void Parse_WithProfileFlag_SetsProfile()
    {
        // Arrange
        var args = new[] { "--profile", "Dev" };

        // Act
        var options = McpSessionOptions.Parse(args);

        // Assert
        options.Profile.Should().Be("Dev");
    }

    [Fact]
    public void Parse_WithEnvironmentFlag_SetsEnvironment()
    {
        // Arrange
        var args = new[] { "--environment", "https://org.crm.dynamics.com" };

        // Act
        var options = McpSessionOptions.Parse(args);

        // Assert
        options.Environment.Should().Be("https://org.crm.dynamics.com");
    }

    [Fact]
    public void Parse_WithMultipleAllowedEnv_AddsAllUrls()
    {
        // Arrange
        var args = new[]
        {
            "--allowed-env", "https://dev.crm.dynamics.com",
            "--allowed-env", "https://test.crm.dynamics.com",
            "--allowed-env", "https://prod.crm.dynamics.com"
        };

        // Act
        var options = McpSessionOptions.Parse(args);

        // Assert
        options.AllowedEnvironments.Should().HaveCount(3);
        options.AllowedEnvironments.Should().ContainInOrder(
            "https://dev.crm.dynamics.com",
            "https://test.crm.dynamics.com",
            "https://prod.crm.dynamics.com");
    }

    [Fact]
    public void Parse_WithNoArgs_ReturnsDefaults()
    {
        // Arrange
        var args = Array.Empty<string>();

        // Act
        var options = McpSessionOptions.Parse(args);

        // Assert
        options.Profile.Should().BeNull();
        options.Environment.Should().BeNull();
        options.AllowedEnvironments.Should().BeEmpty();
    }

    [Fact]
    public void Parse_WithCombinedArgs_SetsAllFields()
    {
        // Arrange
        var args = new[]
        {
            "--profile", "Production",
            "--environment", "https://prod.crm.dynamics.com",
            "--read-only",
            "--allowed-env", "https://prod.crm.dynamics.com",
            "--allowed-env", "https://staging.crm.dynamics.com"
        };

        // Act
        var options = McpSessionOptions.Parse(args);

        // Assert
        options.Profile.Should().Be("Production");
        options.Environment.Should().Be("https://prod.crm.dynamics.com");
        options.AllowedEnvironments.Should().HaveCount(2);
        options.AllowedEnvironments.Should().Contain("https://prod.crm.dynamics.com");
        options.AllowedEnvironments.Should().Contain("https://staging.crm.dynamics.com");
    }

    [Theory]
    [InlineData("--log-level", "Debug")]
    [InlineData("--log-level", "debug")]
    [InlineData("--log-level=Information")]
    public void Parse_WithLogLevel_SetsMinimumLogLevel(params string[] args)
    {
        var options = McpSessionOptions.Parse(args);

        options.MinimumLogLevel.Should().NotBeNull();
    }

    #endregion

    #region Read-only is the only mode

    // 1.x needed --read-only to refuse writes. No tool writes now, so it changes nothing, but it still starts the server.
    [Theory]
    [InlineData("--read-only")]
    [InlineData("--profile", "Dev", "--read-only")]
    [InlineData("--allowed-env", "https://dev.crm.dynamics.com", "--read-only", "--log-level", "Error")]
    public void Parse_ReadOnly_IsAccepted_AndChangesNothing(params string[] args)
    {
        McpSessionOptions.Parse(args).Should().BeEquivalentTo(McpSessionOptions.Parse([.. args.Where(a => a != "--read-only")]));
    }

    [Theory]
    [InlineData("--allow-writes")]
    [InlineData("--profile", "Dev", "--allow-writes")]
    [InlineData("--read-only", "--allow-writes")]
    public void TryParse_AllowWrites_IsUnknown_AndTheServerDoesNotStart(params string[] args)
    {
        McpSessionOptions.TryParse(args, out var options, out var error).Should().BeFalse();

        options.Should().BeNull();
        error.Should().Contain("Unknown argument '--allow-writes'").And.Contain("The server did not start.");
    }

    [Fact]
    public void Parse_WithoutLogLevel_LeavesMinimumLogLevelUnset()
    {
        McpSessionOptions.Parse(new[] { "--read-only" }).MinimumLogLevel.Should().BeNull();
    }

    #endregion

    #region Refused arguments (#1718)

    // Each of these used to be ignored (or swallowed as a value), so the server started
    // on the profile's environment. Each must now refuse start-up.
    [Theory]
    [InlineData("'--readonly'", "did you mean '--read-only'", "--readonly")]
    [InlineData("'--Read-Only'", "did you mean '--read-only'", "--Read-Only")]
    [InlineData("'--read_only'", "did you mean '--read-only'", "--read_only")]
    [InlineData("'-read-only'", "did you mean '--read-only'", "-read-only")]
    [InlineData("'--read-only'", "takes no value", "--read-only=true")]
    [InlineData("'--read-only'", "takes no value", "--read-only=false")]
    [InlineData("'--environment'", "next argument", "--environment=https://org.crm.dynamics.com")]
    [InlineData("'--profile'", "next argument", "--profile=Dev", "--read-only")]
    [InlineData("'--allowed-env'", "next argument", "--allowed-env=https://org.crm.dynamics.com")]
    [InlineData("'--bogus'", "Unknown argument", "--bogus")]
    [InlineData("'--client-secret=...'", "Unknown argument", "--client-secret=hidden")]
    [InlineData("'stray'", "positional", "--read-only", "stray")]
    [InlineData("'read-only'", "positional", "read-only")]
    [InlineData("''", "positional", "")]
    [InlineData("'--'", "Unknown argument", "--", "--read-only")]
    [InlineData("'--profile'", "needs a value", "--profile", "--read-only")]
    [InlineData("'--environment'", "needs a value", "--environment", "--read-only")]
    [InlineData("'--allowed-env'", "needs a value", "--allowed-env", "--read-only")]
    [InlineData("'--allowed-env'", "needs a value", "--allowed-env")]
    [InlineData("'--profile'", "needs a value", "--profile", " ")]
    [InlineData("'--profile'", "more than once", "--profile", "Dev", "--profile", "Prod")]
    [InlineData("'--environment'", "more than once", "--environment", "https://a.crm.dynamics.com", "--environment", "https://b.crm.dynamics.com")]
    [InlineData("'--read-only'", "more than once", "--read-only", "--read-only")]
    [InlineData("'--log-level'", "more than once", "--log-level", "Debug", "--log-level=Error")]
    [InlineData("'--log-level'", "Got 'Verbose'", "--log-level", "Verbose")]
    [InlineData("'--log-level'", "Got 'loud'", "--log-level=loud")]
    [InlineData("'--Log-Level'", "did you mean '--log-level'", "--Log-Level", "Debug")]
    public void TryParse_UnacceptedArgument_RefusesNamingItAndTheAcceptedOnes(
        string named, string reason, params string[] args)
    {
        var accepted = McpSessionOptions.TryParse(args, out var options, out var error);

        accepted.Should().BeFalse();
        options.Should().BeNull();
        error.Should().Contain(named).And.Contain(reason);
        error.Should().Contain("The server did not start.");
        error.Should().Contain("Accepted arguments: " + McpSessionOptions.AcceptedArguments);
    }

    // A value that begins with a dash looks like an option (#1718 review): no profile name
    // (it must start with a letter or digit), environment URL or log level begins with one,
    // so `--allowed-env -read-only` must refuse instead of starting.
    [Theory]
    [InlineData("--profile", "-read-only")]
    [InlineData("--profile", "-ro")]
    [InlineData("--profile", "-")]
    [InlineData("--environment", "-read-only")]
    [InlineData("--environment", "-ro")]
    [InlineData("--environment", "-")]
    [InlineData("--allowed-env", "-read-only")]
    [InlineData("--allowed-env", "-ro")]
    [InlineData("--allowed-env", "-")]
    [InlineData("--log-level", "-read-only")]
    [InlineData("--log-level", "-ro")]
    [InlineData("--log-level", "-")]
    public void TryParse_ValueStartingWithDash_IsRefused(string option, string value)
    {
        var accepted = McpSessionOptions.TryParse(new[] { option, value }, out var options, out var error);

        accepted.Should().BeFalse();
        options.Should().BeNull();
        error.Should().Contain($"'{option}' needs a value").And.Contain("The server did not start.");
    }

    [Fact]
    public void TryParse_UnknownOptionWithValue_DoesNotEchoTheValue()
    {
        McpSessionOptions.TryParse(new[] { "--client-secret=s3cr3t" }, out _, out var error);

        error.Should().NotContain("s3cr3t");
    }

    [Fact]
    public void Parse_UnacceptedArgument_Throws()
    {
        var act = () => McpSessionOptions.Parse(new[] { "--readonly" });

        act.Should().Throw<ArgumentException>().WithMessage("*'--readonly'*");
    }

    [Fact]
    public void TryParse_NullArgs_Throws()
    {
        var act = () => McpSessionOptions.TryParse(null!, out _, out _);

        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region IsVersionRequested Tests

    [Fact]
    public void IsVersionRequested_WithVersionFlag_ReturnsTrue()
    {
        // Arrange
        var args = new[] { "--version" };

        // Act
        var result = McpSessionOptions.IsVersionRequested(args);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void IsVersionRequested_VersionAmongOtherArgs_ReturnsTrue()
    {
        // Arrange — --version must short-circuit no matter where it appears
        // (e.g. `ppds-mcp-server --profile Dev --version`).
        var args = new[] { "--profile", "Dev", "--version", "--read-only" };

        // Act
        var result = McpSessionOptions.IsVersionRequested(args);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void IsVersionRequested_WithoutVersionFlag_ReturnsFalse()
    {
        // Arrange — ordinary session args must take the normal startup path.
        var args = new[] { "--profile", "Dev", "--read-only" };

        // Act
        var result = McpSessionOptions.IsVersionRequested(args);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void IsVersionRequested_EmptyArgs_ReturnsFalse()
    {
        // Arrange
        var args = Array.Empty<string>();

        // Act
        var result = McpSessionOptions.IsVersionRequested(args);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void IsVersionRequested_NullArgs_ThrowsArgumentNullException()
    {
        // Act
        var act = () => McpSessionOptions.IsVersionRequested(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region IsEnvironmentAllowed Tests

    [Fact]
    public void IsEnvironmentAllowed_EmptyList_ReturnsFalse()
    {
        // Arrange
        var options = new McpSessionOptions();

        // Act
        var result = options.IsEnvironmentAllowed("https://org.crm.dynamics.com");

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void IsEnvironmentAllowed_MatchingUrl_ReturnsTrue()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://dev.crm.dynamics.com",
                "https://prod.crm.dynamics.com"
            }
        };

        // Act
        var result = options.IsEnvironmentAllowed("https://prod.crm.dynamics.com");

        // Assert
        result.Should().BeTrue();
    }

    /// <summary>http and https name the same environment, except on this computer.</summary>
    [Theory]
    [InlineData("http://org.crm.dynamics.com", "https://org.crm.dynamics.com", true)]
    [InlineData("https://org.crm.dynamics.com", "http://org.crm.dynamics.com/", true)]
    [InlineData("http://org.crm.dynamics.com", "https://other.crm.dynamics.com", false)]
    [InlineData("http://localhost:5555", "https://localhost:5555", false)]
    public void IsEnvironmentAllowed_HttpAndHttps(string allowed, string target, bool expected)
        => new McpSessionOptions { AllowedEnvironments = [allowed] }.IsEnvironmentAllowed(target).Should().Be(expected);

    [Fact]
    public void IsEnvironmentAllowed_NonMatchingUrl_ReturnsFalse()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://dev.crm.dynamics.com",
                "https://prod.crm.dynamics.com"
            }
        };

        // Act
        var result = options.IsEnvironmentAllowed("https://staging.crm.dynamics.com");

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void IsEnvironmentAllowed_TrailingSlashNormalization_MatchesRegardless()
    {
        // Arrange - allowlist has URL without trailing slash
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://org.crm.dynamics.com"
            }
        };

        // Act - query with trailing slash
        var result = options.IsEnvironmentAllowed("https://org.crm.dynamics.com/");

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void IsEnvironmentAllowed_TrailingSlashInAllowlist_MatchesWithout()
    {
        // Arrange - allowlist has URL with trailing slash
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://org.crm.dynamics.com/"
            }
        };

        // Act - query without trailing slash
        var result = options.IsEnvironmentAllowed("https://org.crm.dynamics.com");

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void IsEnvironmentAllowed_CaseInsensitive_Matches()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://ORG.CRM.DYNAMICS.COM"
            }
        };

        // Act
        var result = options.IsEnvironmentAllowed("https://org.crm.dynamics.com");

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void IsEnvironmentAllowed_CaseInsensitive_UpperCaseQuery()
    {
        // Arrange
        var options = new McpSessionOptions
        {
            AllowedEnvironments = new List<string>
            {
                "https://org.crm.dynamics.com"
            }
        };

        // Act
        var result = options.IsEnvironmentAllowed("HTTPS://ORG.CRM.DYNAMICS.COM");

        // Assert
        result.Should().BeTrue();
    }

    #endregion
}
