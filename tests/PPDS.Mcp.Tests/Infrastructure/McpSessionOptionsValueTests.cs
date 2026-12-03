using FluentAssertions;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// Option values are accepted only when valid for their option (#1718): a misplaced option
/// typed in any dash, or after a space, must never be stored as a value and start the server.
/// </summary>
public sealed class McpSessionOptionsValueTests
{
    private static readonly string[] ValueOptions = { "--profile", "--environment", "--allowed-env", "--log-level" };

    // Bad for every value-taking option.
    private static readonly string[] CommonBadValues =
    {
        "–read-only",            // en dash
        "—read-only",            // em dash
        "−read-only",            // minus sign
        "––read-only",      // two en dashes
        "‐read-only",            // hyphen
        "‑read-only",            // non-breaking hyphen
        "﹣read-only",            // small hyphen-minus
        "－read-only",            // fullwidth hyphen-minus
        " -read-only",                // leading space
        " -read-only",           // non-breaking space, then a dash
        "-read-only",
        "-ro",
        "-",
        "--read-only",
        "",
        " ",
        "\t",
        "\u0001",
        "\u0007read-only",
    };

    public static IEnumerable<object[]> BadValues()
    {
        foreach (var option in ValueOptions)
        {
            foreach (var value in CommonBadValues)
            {
                yield return new object[] { option, value };
            }
        }

        foreach (var value in new[]
                 {
                     " Dev", "Dev ", "Dev\t", "_Dev", "Dev!", "Dev-", "Dév", "Dev\u0001",
                     new string('a', 31), "+1", " 1", "-1", "[]", "[x]", "[-1]", "[ 1]", "[1]x", "[1] -read-only", "[1] –read-only",
                 })
        {
            yield return new object[] { "--profile", value };
        }

        foreach (var option in new[] { "--environment", "--allowed-env" })
        {
            foreach (var value in new[]
                     {
                         "contoso", "org.crm.dynamics.com", "ftp://org.crm.dynamics.com",
                         "https://org.crm.dynamics.com/?x=1", "https://org.crm.dynamics.com/#x",
                         "https://user@org.crm.dynamics.com", "https://a.crm.dynamics.com,https://b.crm.dynamics.com",
                         " https://org.crm.dynamics.com", "https://org.crm.dynamics.com\u0001",
                     })
            {
                yield return new object[] { option, value };
            }
        }

        foreach (var value in new[] { " Warning", "Warning ", "7", "+2", "-0", "02", "Debug, Trace", "Verbose", "Warning\u0001" })
        {
            yield return new object[] { "--log-level", value };
        }
    }

    [Theory]
    [MemberData(nameof(BadValues))]
    public void TryParse_ValueNotValidForTheOption_IsRefused(string option, string value)
    {
        var accepted = McpSessionOptions.TryParse(new[] { option, value }, out var options, out var error);

        accepted.Should().BeFalse($"'{option}' must not accept {Describe(value)}");
        options.Should().BeNull();
        error.Should().Contain($"'{option}' needs a value").And.Contain("The server did not start.");
    }

    [Theory]
    [MemberData(nameof(BadValues))]
    public void TryParse_ValueNotValidForTheOption_IsRefusedAlongsideReadOnly(string option, string value)
    {
        // The shape of the defect: a misplaced value before the real --read-only.
        var accepted = McpSessionOptions.TryParse(new[] { option, value, "--read-only" }, out var options, out _);

        accepted.Should().BeFalse();
        options.Should().BeNull();
    }

    [Fact]
    public void TryParse_InvalidLogLevelInline_IsRefused()
    {
        McpSessionOptions.TryParse(new[] { "--log-level=–read-only" }, out _, out var error).Should().BeFalse();
        error.Should().Contain("'--log-level' needs a value");
    }

    [Fact]
    public void TryParse_Refusal_NamesTheValueReceivedWithInvisibleCharactersEscaped()
    {
        McpSessionOptions.TryParse(new[] { "--allowed-env", " -read-only" }, out _, out var error);

        error.Should().Contain("'--allowed-env' needs a value").And.Contain("Got '\\u00A0-read-only'.");
    }

    public static IEnumerable<object?[]> GoodLaunches()
    {
        // README, specs/mcp.md examples, docs/SAFE-SHAKEDOWN.md.
        yield return new object?[] { new string[0], null, null, new string[0], false };
        yield return new object?[] { new[] { "--profile", "Dev" }, "Dev", null, new string[0], false };
        yield return new object?[]
        {
            new[]
            {
                "--profile", "Dev", "--environment", "https://contoso-dev.crm.dynamics.com",
                "--allowed-env", "https://contoso-dev.crm.dynamics.com", "--allowed-env", "https://contoso-test.crm.dynamics.com",
            },
            "Dev", "https://contoso-dev.crm.dynamics.com",
            new[] { "https://contoso-dev.crm.dynamics.com", "https://contoso-test.crm.dynamics.com" }, false,
        };
        yield return new object?[] { new[] { "--profile", "Prod", "--read-only" }, "Prod", null, new string[0], true };
        yield return new object?[] { new[] { "--read-only" }, null, null, new string[0], true };
        yield return new object?[] { new[] { "--environment", "https://org.crm.dynamics.com" }, null, "https://org.crm.dynamics.com", new string[0], false };

        // Names and URLs with hyphens inside, index forms, trailing slash, upper case, http.
        foreach (var profile in new[] { "my-dev-profile", "My Profile", "dev_1", "a", "0", "1", "12", "[1]", "[12]", "[1] Dev", "[2] my-dev profile", new string('a', 30) })
        {
            yield return new object?[] { new[] { "--profile", profile, "--read-only" }, profile, null, new string[0], true };
        }

        foreach (var url in new[]
                 {
                     "https://contoso-dev.crm4.dynamics.com", "https://org.crm.dynamics.com/", "HTTPS://ORG.CRM.DYNAMICS.COM",
                     "https://Org.Crm.Dynamics.Com/", "http://localhost:5555/org", "https://org.crm.dynamics.com:443",
                 })
        {
            yield return new object?[] { new[] { "--environment", url, "--allowed-env", url }, null, url, new[] { url }, false };
        }
    }

    [Theory]
    [MemberData(nameof(GoodLaunches))]
    public void TryParse_DocumentedAndValidLaunches_StartWithTheSameMeaning(
        string[] args, string? profile, string? environment, string[] allowed, bool readOnly)
    {
        var accepted = McpSessionOptions.TryParse(args, out var options, out var error);

        accepted.Should().BeTrue(error);
        options!.Profile.Should().Be(profile);
        options.Environment.Should().Be(environment);
        options.AllowedEnvironments.Should().Equal(allowed);
        options.ReadOnly.Should().Be(readOnly);
    }

    [Theory]
    [InlineData("Trace")]
    [InlineData("debug")]
    [InlineData("INFORMATION")]
    [InlineData("Warning")]
    [InlineData("Error")]
    [InlineData("Critical")]
    [InlineData("None")]
    [InlineData("0")]
    [InlineData("6")]
    public void TryParse_LogLevelNamesAndNumbers_AreAccepted(string level)
    {
        McpSessionOptions.TryParse(new[] { "--log-level", level }, out var options, out var error).Should().BeTrue(error);
        options!.MinimumLogLevel.Should().NotBeNull();
        McpSessionOptions.TryParse(new[] { "--log-level=" + level }, out _, out error).Should().BeTrue(error);
    }

    private static string Describe(string value) =>
        "'" + string.Concat(value.Select(c => c is < ' ' or > '~' ? $"\\u{(int)c:X4}" : c.ToString())) + "'";
}
