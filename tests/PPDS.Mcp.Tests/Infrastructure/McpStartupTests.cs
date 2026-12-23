using FluentAssertions;
using Microsoft.Extensions.Logging;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// The server's start-up decision (#1718): refused arguments exit non-zero with a message on
/// stderr and nothing on stdout, before any session options exist to host a server with.
/// </summary>
public sealed class McpStartupTests
{
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    [Theory]
    [InlineData("--readonly")]
    [InlineData("--Read-Only")]
    [InlineData("--read-only=true")]
    [InlineData("--environment=https://org.crm.dynamics.com")]
    [InlineData("--profile", "Prod", "--bogus")]
    [InlineData("--profile", "Prod", "positional")]
    [InlineData("--allowed-env", "--read-only")]
    [InlineData("--allowed-env", "-read-only")]
    [InlineData("--profile", "-read-only")]
    [InlineData("--environment", "-ro")]
    [InlineData("--allowed-env", "https://org.crm.dynamics.com", "--allowed-env", "-")]
    public void Decide_RefusedArguments_ExitsWithoutStartingAndWritesOnlyToStderr(params string[] args)
    {
        var startup = McpStartup.Decide(args, null, _stdout, _stderr);

        startup.ExitCode.Should().Be(McpStartup.InvalidArgumentsExitCode).And.NotBe(0);
        startup.SessionOptions.Should().BeNull();
        _stdout.ToString().Should().BeEmpty("stdout is reserved for the MCP protocol");
        _stderr.ToString().Should().Contain("The server did not start.")
            .And.Contain("Accepted arguments:");
    }

    [Fact]
    public void Decide_ReadOnly_StillStarts()
    {
        var startup = McpStartup.Decide(new[] { "--profile", "Prod", "--read-only" }, null, _stdout, _stderr);

        startup.ExitCode.Should().BeNull();
        startup.SessionOptions!.Profile.Should().Be("Prod");
        _stdout.ToString().Should().BeEmpty();
        _stderr.ToString().Should().BeEmpty();
    }

    [Fact]
    public void Decide_DocumentedArguments_RunAsBefore()
    {
        var startup = McpStartup.Decide(
            new[]
            {
                "--profile", "Dev",
                "--environment", "https://contoso-dev.crm.dynamics.com",
                "--allowed-env", "https://contoso-dev.crm.dynamics.com",
                "--allowed-env", "https://contoso-test.crm.dynamics.com",
            },
            null, _stdout, _stderr);

        startup.ExitCode.Should().BeNull();
        var options = startup.SessionOptions!;
        options.Profile.Should().Be("Dev");
        options.Environment.Should().Be("https://contoso-dev.crm.dynamics.com");
        options.AllowedEnvironments.Should().HaveCount(2);
        startup.LogLevel.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public void Decide_ValuesWithInnerHyphens_RunAsBefore()
    {
        var startup = McpStartup.Decide(
            new[]
            {
                "--profile", "my-dev-profile",
                "--environment", "https://contoso-dev.crm.dynamics.com",
                "--allowed-env", "https://contoso-test.crm.dynamics.com",
                "--read-only",
            },
            null, _stdout, _stderr);

        startup.ExitCode.Should().BeNull();
        var options = startup.SessionOptions!;
        options.Profile.Should().Be("my-dev-profile");
        options.Environment.Should().Be("https://contoso-dev.crm.dynamics.com");
        options.AllowedEnvironments.Should().Equal("https://contoso-test.crm.dynamics.com");
        _stdout.ToString().Should().BeEmpty();
        _stderr.ToString().Should().BeEmpty();
    }

    [Fact]
    public void Decide_NoArguments_RunsWithDefaults()
    {
        var startup = McpStartup.Decide(Array.Empty<string>(), null, _stdout, _stderr);

        startup.ExitCode.Should().BeNull();
        startup.SessionOptions.Should().NotBeNull();
        startup.LogLevel.Should().Be(LogLevel.Warning);
    }

    [Theory]
    [InlineData("--allow-writes")]
    [InlineData("--allow-writes", "--read-only")]
    [InlineData("--read-only", "--profile", "Dev", "--allow-writes")]
    [InlineData("--allow-writes=true")]
    [InlineData("--allow-writes", "--allow-writes")]
    [InlineData("--profile", "--allow-writes")]
    [InlineData("--environment", "https://org.crm.dynamics.com/--allow-writes")]
    [InlineData("--allow-writes", "--environment", "https://org.crm.dynamics.com/--read-only")]
    public void Decide_AllowWrites_ExitsWithoutStarting(params string[] args)
    {
        var startup = McpStartup.Decide(args, null, _stdout, _stderr);

        startup.ExitCode.Should().Be(McpStartup.InvalidArgumentsExitCode);
        startup.SessionOptions.Should().BeNull();
        _stdout.ToString().Should().BeEmpty();
        _stderr.ToString().Should().Contain("The server did not start.").And.Contain("--allow-writes");
    }

    [Fact]
    public void Decide_Version_PrintsToStdoutAndExitsZero()
    {
        var startup = McpStartup.Decide(new[] { "--profile", "Dev", "--version" }, null, _stdout, _stderr);

        startup.ExitCode.Should().Be(0);
        startup.SessionOptions.Should().BeNull();
        _stdout.ToString().Should().NotBeNullOrWhiteSpace();
        _stderr.ToString().Should().BeEmpty();
    }

    /// <summary>The documented check of an installation (#2546).</summary>
    [Theory]
    [InlineData("--help")]
    [InlineData("--profile", "Dev", "--help")]
    [InlineData("--help", "--bogus")]
    public void Decide_Help_PrintsTheAcceptedArgumentsToStdoutAndExitsZero(params string[] args)
    {
        var startup = McpStartup.Decide(args, null, _stdout, _stderr);

        startup.ExitCode.Should().Be(0);
        startup.SessionOptions.Should().BeNull();
        _stdout.ToString().Should().Contain(McpSessionOptions.AcceptedArguments);
        _stderr.ToString().Should().BeEmpty();
    }

    [Theory]
    [InlineData("--Help")]
    [InlineData("--help=true")]
    public void Decide_MisspelledHelp_IsRefusedAndNamesTheRightOne(string arg)
    {
        var startup = McpStartup.Decide(new[] { arg }, null, _stdout, _stderr);

        startup.ExitCode.Should().Be(McpStartup.InvalidArgumentsExitCode);
        _stdout.ToString().Should().BeEmpty();
        _stderr.ToString().Should().Contain("'--help'");
    }

    [Theory]
    [InlineData(null, null, LogLevel.Warning)]
    [InlineData(null, "Debug", LogLevel.Debug)]
    [InlineData(null, "not-a-level", LogLevel.Warning)]
    [InlineData("Error", "Debug", LogLevel.Error)]
    public void Decide_LogLevel_FlagThenVariableThenWarning(string? flag, string? variable, LogLevel expected)
    {
        var args = flag is null ? Array.Empty<string>() : new[] { "--log-level", flag };

        var startup = McpStartup.Decide(args, variable, _stdout, _stderr);

        startup.LogLevel.Should().Be(expected);
    }
}
