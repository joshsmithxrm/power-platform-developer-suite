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
    public void Parse_WithReadOnlyFlag_SetsReadOnly()
    {
        // Arrange
        var args = new[] { "--read-only" };

        // Act
        var options = McpSessionOptions.Parse(args);

        // Assert
        options.ReadOnly.Should().BeTrue();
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
        options.ReadOnly.Should().BeTrue("the server is read-only unless --allow-writes is given (#1786)");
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
        options.ReadOnly.Should().BeTrue();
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
        options.ReadOnly.Should().BeTrue();
    }

    #endregion

    #region Write mode (#1786)

    [Fact]
    public void Parse_AllowWrites_IsTheOnlyWayToAWritableSession()
    {
        McpSessionOptions.Parse(new[] { "--allow-writes" }).ReadOnly.Should().BeFalse();
        McpSessionOptions.Parse(new[]
        {
            "--profile", "Dev", "--environment", "https://org.crm.dynamics.com", "--allow-writes",
            "--allowed-env", "https://org.crm.dynamics.com", "--log-level", "Error",
        }).ReadOnly.Should().BeFalse();
    }

    // --read-only alone is the default: the same options as no argument at all.
    [Theory]
    [InlineData]
    [InlineData("--read-only")]
    [InlineData("--profile", "Dev")]
    [InlineData("--profile", "Dev", "--read-only")]
    [InlineData("--read-only", "--profile", "Dev")]
    public void Parse_WithoutAllowWrites_IsReadOnly(params string[] args)
    {
        McpSessionOptions.Parse(args).ReadOnly.Should().BeTrue();
    }

    [Theory]
    [InlineData("--allow-writes", "--read-only")]
    [InlineData("--read-only", "--allow-writes")]
    [InlineData("--read-only", "--profile", "Dev", "--allow-writes")]
    [InlineData("--allow-writes", "--environment", "https://org.crm.dynamics.com", "--read-only")]
    public void TryParse_AllowWritesWithReadOnly_RefusesStartUp(params string[] args)
    {
        McpSessionOptions.TryParse(args, out var options, out var error).Should().BeFalse();

        options.Should().BeNull();
        error.Should().Contain("'--allow-writes' and '--read-only' contradict each other").And.Contain("The server did not start.");
    }

    // Nothing but an exact, stand-alone --allow-writes can produce a writable session. Each of these either refuses
    // start-up, or starts read-only with the text kept as the value of another option.
    [Theory]
    [InlineData("'--allow-writes'", "takes no value", "--allow-writes=true")]
    [InlineData("'--allow-writes'", "takes no value", "--allow-writes=")]
    [InlineData("'--Allow-Writes'", "did you mean '--allow-writes'", "--Allow-Writes")]
    [InlineData("'--ALLOW-WRITES'", "did you mean '--allow-writes'", "--ALLOW-WRITES")]
    [InlineData("'--allow_writes'", "did you mean '--allow-writes'", "--allow_writes")]
    [InlineData("'--allowwrites'", "did you mean '--allow-writes'", "--allowwrites")]
    [InlineData("'-allow-writes'", "did you mean '--allow-writes'", "-allow-writes")]
    [InlineData("'--allow-write'", "Unknown argument", "--allow-write")]
    [InlineData("'--allow-writes'", "more than once", "--allow-writes", "--allow-writes")]
    [InlineData("'allow-writes'", "positional", "allow-writes")]
    [InlineData("'--allow-writes '", "Unknown argument", "--allow-writes ")]
    [InlineData("' --allow-writes'", "positional", " --allow-writes")]
    [InlineData("'--allow-writes --profile'", "Unknown argument", "--allow-writes --profile", "Dev")]
    [InlineData("'--profile'", "Got '--allow-writes'", "--profile", "--allow-writes")]
    [InlineData("'--environment'", "Got '--allow-writes'", "--environment", "--allow-writes")]
    [InlineData("'--allowed-env'", "Got '--allow-writes'", "--allowed-env", "--allow-writes")]
    [InlineData("'--log-level'", "Got '--allow-writes'", "--log-level", "--allow-writes")]
    [InlineData("'--environment'", "Got 'https://org.crm.dynamics.com/--allow-writes'", "--environment", "https://org.crm.dynamics.com/--allow-writes")]
    [InlineData("'--allowed-env'", "Got 'https://org.crm.dynamics.com/--allow-writes'", "--allowed-env", "https://org.crm.dynamics.com/--allow-writes")]
    [InlineData("'--environment'", "Got 'https://org.crm.dynamics.com --allow-writes'", "--environment", "https://org.crm.dynamics.com --allow-writes")]
    [InlineData("'--environment'", "Got 'https://--allow-writes/'", "--environment", "https://--allow-writes/")]
    public void TryParse_AllowWritesNotGivenExactlyAndAlone_RefusesStartUp(string named, string reason, params string[] args)
    {
        McpSessionOptions.TryParse(args, out var options, out var error).Should().BeFalse();

        options.Should().BeNull();
        error.Should().Contain(named).And.Contain(reason).And.Contain("The server did not start.");
    }

    // A value that may legally contain the text: the session starts, read-only, and the text is only a value.
    [Theory]
    [InlineData("--profile", "Dev --allow-writes")]
    [InlineData("--profile", "Dev--allow-writes")]
    [InlineData("--profile", "allow-writes")]
    [InlineData("--environment", "https://allow-writes.crm.dynamics.com")]
    [InlineData("--allowed-env", "https://org.crm.dynamics.com/allow-writes")]
    public void Parse_ValueContainingAllowWrites_StaysReadOnly(string option, string value)
    {
        var options = McpSessionOptions.Parse(new[] { option, value });

        options.ReadOnly.Should().BeTrue();
    }

    [Fact]
    public void Parse_WithoutLogLevel_LeavesMinimumLogLevelUnset()
    {
        McpSessionOptions.Parse(new[] { "--read-only" }).MinimumLogLevel.Should().BeNull();
    }

    [Fact]
    public void Parse_ReadOnlyAnywhereAmongValuedOptions_IsReadOnly()
    {
        var options = McpSessionOptions.Parse(new[]
        {
            "--allowed-env", "https://dev.crm.dynamics.com", "--read-only", "--log-level", "Error",
        });

        options.ReadOnly.Should().BeTrue();
        options.AllowedEnvironments.Should().Equal("https://dev.crm.dynamics.com");
    }

    #endregion

    #region Refused arguments (#1718)

    // Each of these used to be ignored (or swallowed as a value), so the server started
    // read-write on the profile's environment. Each must now refuse start-up.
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
    // so `--allowed-env -read-only` must refuse instead of starting writable.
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
