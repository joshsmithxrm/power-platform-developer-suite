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

    private static readonly string[] UnicodeDashes =
    {
        "‐", "‑", "‒", "–", "—", "―", "−", "﹘", "﹣", "－",
    };

    private static readonly string[] FormatCharacters =
    {
        "​", "‌", "‍", "‎", "‏", "⁠", "﻿",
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
                     " Dev", "Dev ", "Dev\t", "Dev\n", "_Dev", "Dev!", "Dev-", "Dév", "Dev\u0001",
                     new string('a', 31), "+1", " 1", "-1", "[]", "[x]", "[-1]", "[ 1]", "[1]x", "[1] -read-only", "[1] –read-only",
                     // [N] Name resolves by N alone and ignores the name (round 4, M1).
                     "[1] read-only", "[1] readonly", "[1] ro", "[1] Dev", "[2] my-dev profile", "[1] ",
                 })
        {
            yield return new object[] { "--profile", value };
        }

        foreach (var format in FormatCharacters)
        {
            foreach (var value in new[] { format + "Dev", "De" + format + "v", "Dev" + format, "[1" + format + "]" })
            {
                yield return new object[] { "--profile", value };
            }
        }

        const string url = "https://org.crm.dynamics.com";
        foreach (var option in new[] { "--environment", "--allowed-env" })
        {
            foreach (var value in new[]
                     {
                         "https://--read-only/", "http://-read-only", "https://-read-only.crm.dynamics.com", "http:--read-only",
                         "https:--read-only", "https://", "org.crm.dynamics.com/ --read-only",
                         url + "/ --read-only", url + " --read-only", url + " -read-only", url + "\t--read-only",
                         " " + url, url + " ", url + "/\t", "https://org.crm.dynamics.com/a b",
                         "https://org–x.crm.dynamics.com", url + "/–read-only", url + "/−read-only",
                         // A path that is a merged flag, an escaped or unusual character, or more than one segment
                         // (round 4, R4-M1; S3).
                         url + "/--read-only", url + "/-read-only", url + "/--readonly", url + "//--read-only",
                         url + "/--Read-Only", url + "/%20--read-only", url + "/+--read-only", url + "/\"--read-only",
                         url + "/'--read-only", url + "/;--read-only", url + "/,--read-only", url + "/&--read-only",
                         url + "/|--read-only", url + "/\\--read-only", url + "/%E2%80%93read-only", url + "/ㅤ--read-only",
                         url + "/--allow-writes", url + "/org/--read-only", url + "/a/b", url + "/.hidden", url + "/_org",
                         url + "/,https://b.crm.dynamics.com", "http://localhost:5555/org/--read-only",
                     })
            {
                yield return new object[] { option, value };
            }

            foreach (var dash in UnicodeDashes)
            {
                yield return new object[] { option, url + "/" + dash + "read-only" };
                yield return new object[] { option, "https://org" + dash + "x.crm.dynamics.com" };
            }

            foreach (var format in FormatCharacters)
            {
                yield return new object[] { option, format + url };
                yield return new object[] { option, "https://org" + format + ".crm.dynamics.com" };
                yield return new object[] { option, url + format };
            }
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
        // The shape of the defect: a misplaced value with a real --read-only before or after it.
        McpSessionOptions.TryParse(new[] { option, value, "--read-only" }, out var after, out _).Should().BeFalse();
        after.Should().BeNull();
        McpSessionOptions.TryParse(new[] { "--read-only", option, value }, out var before, out _).Should().BeFalse();
        before.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(BadValues))]
    public void TryParse_ValueNotValidForTheOption_IsRefusedAlongsideAllowWrites(string option, string value)
    {
        // A refused value never starts a writable server either, whichever side --allow-writes is on (#1786).
        McpSessionOptions.TryParse(new[] { option, value, "--allow-writes" }, out var after, out _).Should().BeFalse();
        after.Should().BeNull();
        McpSessionOptions.TryParse(new[] { "--allow-writes", option, value }, out var before, out _).Should().BeFalse();
        before.Should().BeNull();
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
        // README, specs/mcp.md examples, docs/SAFE-SHAKEDOWN.md. Read-only unless --allow-writes is given (#1786).
        yield return new object?[] { new string[0], null, null, new string[0], true };
        yield return new object?[] { new[] { "--profile", "Dev" }, "Dev", null, new string[0], true };
        yield return new object?[] { new[] { "--profile", "Dev", "--allow-writes" }, "Dev", null, new string[0], false };
        yield return new object?[]
        {
            new[]
            {
                "--profile", "Dev", "--environment", "https://contoso-dev.crm.dynamics.com",
                "--allowed-env", "https://contoso-dev.crm.dynamics.com", "--allowed-env", "https://contoso-test.crm.dynamics.com",
            },
            "Dev", "https://contoso-dev.crm.dynamics.com",
            new[] { "https://contoso-dev.crm.dynamics.com", "https://contoso-test.crm.dynamics.com" }, true,
        };
        yield return new object?[]
        {
            new[]
            {
                "--profile", "Dev", "--environment", "https://contoso-dev.crm.dynamics.com",
                "--allowed-env", "https://contoso-dev.crm.dynamics.com", "--allowed-env", "https://contoso-test.crm.dynamics.com",
                "--allow-writes",
            },
            "Dev", "https://contoso-dev.crm.dynamics.com",
            new[] { "https://contoso-dev.crm.dynamics.com", "https://contoso-test.crm.dynamics.com" }, false,
        };
        yield return new object?[] { new[] { "--profile", "Prod", "--read-only" }, "Prod", null, new string[0], true };
        yield return new object?[] { new[] { "--read-only" }, null, null, new string[0], true };
        yield return new object?[] { new[] { "--environment", "https://org.crm.dynamics.com" }, null, "https://org.crm.dynamics.com", new string[0], true };

        // Names and URLs with hyphens inside, index forms, trailing slash, upper case, http.
        foreach (var profile in new[] { "my-dev-profile", "My Profile", "dev_1", "a", "0", "1", "12", "[1]", "[12]", "read-only", "ro", new string('a', 30) })
        {
            yield return new object?[] { new[] { "--profile", profile, "--read-only" }, profile, null, new string[0], true };
        }

        foreach (var url in new[]
                 {
                     "https://contoso-dev.crm4.dynamics.com", "https://org.crm.dynamics.com/", "HTTPS://ORG.CRM.DYNAMICS.COM",
                     "https://Org.Crm.Dynamics.Com/", "http://localhost:5555/org", "https://org.crm.dynamics.com:443",
                     "https://org.crm.dynamics.com.", "https://org.crm.dynamics.com:8443/", "https://10.0.0.1", "https://[::1]:8443/org",
                     "http://crm-server/contoso-org/", "https://org.crm.dynamics.com/a-b", "http://crm-server/org.1_x",
                     "https://org.crm.dynamics.com/read-only",
                 })
        {
            yield return new object?[] { new[] { "--environment", url, "--allowed-env", url }, null, url, new[] { url }, true };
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
