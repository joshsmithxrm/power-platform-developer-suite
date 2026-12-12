using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// Configuration options for an MCP server session.
/// Parsed from command-line arguments at startup.
/// </summary>
public sealed class McpSessionOptions
{
    /// <summary>
    /// Lock the session to a specific profile name.
    /// If null, captures the active profile at server startup.
    /// </summary>
    public string? Profile { get; set; }

    /// <summary>
    /// Lock the session to a specific environment URL.
    /// If null, uses the profile's default environment.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// When true (the default), every writing tool is refused with <c>Environment.ReadOnly</c> before anything is
    /// sent to Dataverse. Only <c>--allow-writes</c> on the command line sets it to false (#1786).
    /// </summary>
    public bool ReadOnly { get; set; } = true;

    /// <summary>
    /// The sentence every refusal of a write in a read-only session ends with: it names the start-up option that
    /// allows writes (#1786).
    /// </summary>
    public const string AllowWritesHint =
        "Writes are refused unless the server is started with --allow-writes.";

    /// <summary>
    /// Allowed environment URLs for ppds_env_select. If empty, environment
    /// switching is disabled (locked to the initial environment).
    /// </summary>
    public List<string> AllowedEnvironments { get; set; } = new();

    /// <summary>
    /// Checks whether the given URL is in the allowed environments list.
    /// </summary>
    public bool IsEnvironmentAllowed(string url)
    {
        if (AllowedEnvironments.Count == 0)
            return false; // No allowlist = no switching

        var normalized = PPDS.Cli.Services.Environment.EnvironmentConfirmationService.NormalizeUrl(url);
        return AllowedEnvironments.Any(e =>
            PPDS.Cli.Services.Environment.EnvironmentConfirmationService.NormalizeUrl(e).Equals(normalized, StringComparison.Ordinal));
    }

    /// <summary>
    /// Checks whether the arguments request version output (<c>--version</c> anywhere in
    /// the argument list, regardless of other flags). A version request short-circuits
    /// server startup entirely: Program.cs prints the resolved version to stdout and
    /// exits instead of hosting, so <see cref="Parse"/> semantics never apply.
    /// </summary>
    public static bool IsVersionRequested(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        return args.Contains("--version", StringComparer.Ordinal);
    }

    /// <summary>
    /// The log level given with <c>--log-level</c>, or null when the argument was not given
    /// (the server then falls back to <c>PPDS_MCP_LOG_LEVEL</c>, then Warning).
    /// </summary>
    public LogLevel? MinimumLogLevel { get; set; }

    /// <summary>
    /// The accepted server arguments, as named in a refusal message.
    /// </summary>
    public const string AcceptedArguments =
        "--profile <name>, --environment <url>, --allowed-env <url> (repeatable), --allow-writes, --read-only, " +
        "--log-level <level> (or --log-level=<level>; Trace, Debug, Information, Warning, Error, Critical, None), --version";

    private const string ProfileOption = "--profile";
    private const string EnvironmentOption = "--environment";
    private const string AllowedEnvOption = "--allowed-env";
    private const string AllowWritesSwitch = "--allow-writes";
    private const string ReadOnlySwitch = "--read-only";
    private const string LogLevelOption = "--log-level";
    private const string VersionSwitch = "--version";

    private static readonly string[] KnownNames =
    {
        ProfileOption, EnvironmentOption, AllowedEnvOption, AllowWritesSwitch, ReadOnlySwitch, LogLevelOption, VersionSwitch,
    };

    /// <summary>
    /// Parses command-line arguments into session options, or throws
    /// <see cref="ArgumentException"/> with the refusal message when any argument is not
    /// one the server accepts. See <see cref="TryParse"/> for the rules.
    /// </summary>
    public static McpSessionOptions Parse(string[] args)
    {
        if (!TryParse(args, out var options, out var error))
        {
            throw new ArgumentException(error, nameof(args));
        }

        return options;
    }

    /// <summary>
    /// Parses command-line arguments into session options. The session is read-only unless
    /// <c>--allow-writes</c> is given as an argument of its own, in a position where it is not
    /// the value of another option (#1786); <c>--read-only</c> is accepted and means the
    /// default, and giving both is refused. Every argument must be one the server accepts,
    /// spelled exactly (see <see cref="AcceptedArguments"/>); anything else is refused (#1718).
    /// Refused: an unknown or differently cased option, a positional argument, a value given
    /// to <c>--allow-writes</c>, <c>--read-only</c> or <c>--version</c>, a <c>--name=value</c> form other
    /// than <c>--log-level=</c>, a missing value, a value that is not valid for its option
    /// (see <see cref="IsValidProfileValue"/>, <see cref="IsValidEnvironmentUrl"/> and
    /// <see cref="TryParseLogLevelArgument"/>; so <c>--profile --read-only</c> and
    /// <c>--allowed-env -read-only</c> in any dash or with a leading space are refused), and a
    /// repeat of any argument except <c>--allowed-env</c>. Parsing stops at the first refused argument.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <param name="options">The parsed options when the arguments are accepted.</param>
    /// <param name="error">The refusal message, naming the argument and the accepted ones.</param>
    /// <returns>True when every argument is accepted.</returns>
    public static bool TryParse(
        string[] args,
        [NotNullWhen(true)] out McpSessionOptions? options,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        var result = new McpSessionOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        options = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg.StartsWith(LogLevelOption + "=", StringComparison.Ordinal))
            {
                if (!seen.Add(LogLevelOption))
                {
                    error = Refusal($"'{LogLevelOption}' is given more than once.");
                    return false;
                }

                var inline = arg.Substring(LogLevelOption.Length + 1);
                if (!TryParseLogLevelArgument(inline, out var level))
                {
                    error = InvalidValue(LogLevelOption, inline);
                    return false;
                }

                result.MinimumLogLevel = level;
                continue;
            }

            switch (arg)
            {
                case AllowWritesSwitch:
                case ReadOnlySwitch:
                case VersionSwitch:
                    if (!seen.Add(arg))
                    {
                        error = Refusal($"'{arg}' is given more than once.");
                        return false;
                    }

                    // The two modes contradict each other: refuse rather than pick one (#1786).
                    if (seen.Contains(AllowWritesSwitch) && seen.Contains(ReadOnlySwitch))
                    {
                        error = Refusal($"'{AllowWritesSwitch}' and '{ReadOnlySwitch}' contradict each other; " +
                            $"give '{AllowWritesSwitch}' to allow writes, or neither for a read-only server.");
                        return false;
                    }

                    // The only place writes are allowed: an exact, stand-alone --allow-writes (#1786).
                    if (arg == AllowWritesSwitch)
                    {
                        result.ReadOnly = false;
                    }

                    continue;

                case ProfileOption:
                case EnvironmentOption:
                case AllowedEnvOption:
                case LogLevelOption:
                    if (arg != AllowedEnvOption && !seen.Add(arg))
                    {
                        error = Refusal($"'{arg}' is given more than once.");
                        return false;
                    }

                    if (i + 1 >= args.Length)
                    {
                        error = Refusal($"'{arg}' needs a value: {ValueDescription(arg)}. None was given.");
                        return false;
                    }

                    // Only a value valid for the option is accepted (#1718): anything else, such
                    // as a misplaced option in any dash (`--allowed-env -read-only`, an en dash,
                    // a leading space), refuses start-up rather than being stored.
                    var value = args[++i];
                    switch (arg)
                    {
                        case ProfileOption when IsValidProfileValue(value):
                            result.Profile = value;
                            continue;
                        case EnvironmentOption when IsValidEnvironmentUrl(value):
                            result.Environment = value;
                            continue;
                        case AllowedEnvOption when IsValidEnvironmentUrl(value):
                            result.AllowedEnvironments.Add(value);
                            continue;
                        case LogLevelOption when TryParseLogLevelArgument(value, out var level):
                            result.MinimumLogLevel = level;
                            continue;
                    }

                    error = InvalidValue(arg, value);
                    return false;
            }

            error = Refusal(DescribeUnrecognised(arg));
            return false;
        }

        options = result;
        error = null;
        return true;
    }

    /// <summary>
    /// Parses a log level as the server always has: a <see cref="LogLevel"/> name ignoring
    /// case, or a defined numeric value.
    /// </summary>
    internal static bool TryParseLogLevel(string raw, out LogLevel level)
    {
        if (Enum.TryParse(raw, ignoreCase: true, out level) && Enum.IsDefined(typeof(LogLevel), level))
        {
            return true;
        }

        level = LogLevel.Warning;
        return false;
    }

    private static string DescribeUnrecognised(string arg)
    {
        var equals = arg.IndexOf('=', StringComparison.Ordinal);
        var name = arg.StartsWith("-", StringComparison.Ordinal) && equals > 0 ? arg.Substring(0, equals) : arg;

        if (equals > 0 && KnownNames.Contains(name, StringComparer.Ordinal))
        {
            return name is AllowWritesSwitch or ReadOnlySwitch or VersionSwitch
                ? $"'{name}' takes no value; give it on its own, not as '{name}=...'."
                : $"'{name}' takes its value as the next argument ('{name} <value>'), not as '{name}=...'.";
        }

        if (!name.StartsWith("-", StringComparison.Ordinal))
        {
            return $"Unexpected argument '{name}'; the server takes no positional arguments.";
        }

        var suggestion = KnownNames.FirstOrDefault(known => Normalise(known) == Normalise(name));
        var shown = equals > 0 ? name + "=..." : name;
        return suggestion is null
            ? $"Unknown argument '{shown}'."
            : $"Unknown argument '{shown}'; did you mean '{suggestion}'?";
    }

    /// <summary>
    /// A <c>--profile</c> value that can name a profile: a profile name as the profile store
    /// validates names (a letter or digit, then letters, digits, spaces, hyphens or
    /// underscores, ending with a letter or digit, at most 30 characters), a profile index
    /// (<c>1</c>) or <c>[1]</c>. The displayed form <c>[1] Name</c> is not accepted:
    /// <c>ProfileCollection.GetByNameOrIndex</c> resolves it by the index alone and ignores
    /// the name, so <c>[1] read-only</c> would select profile 1 writable (#1718).
    /// </summary>
    internal static bool IsValidProfileValue(string value)
    {
        if (IsIndex(value) || IsProfileName(value))
        {
            return true;
        }

        return value.Length > 2 && value[0] == '[' && value[^1] == ']' && IsIndex(value[1..^1]);
    }

    /// <summary>
    /// An environment URL the server can use: what it later requires of <c>--environment</c>
    /// and <c>--allowed-env</c> values (an absolute http or https URL without credentials,
    /// query or fragment; <c>EnvironmentConfirmationService.NormalizeUrl</c>), whose host is a
    /// DNS name or an IP address, with at most one path segment (see <see cref="EnvironmentPathPattern"/>) and
    /// no whitespace, control, format (zero-width) or dash-like non-ASCII character anywhere. So
    /// <c>https://--read-only/</c>, <c>https://org.crm.dynamics.com/ --read-only</c> and
    /// <c>https://org.crm.dynamics.com/--read-only</c> are refused (#1718).
    /// </summary>
    internal static bool IsValidEnvironmentUrl(string value)
    {
        if (value.Any(IsForbiddenInUrlValue))
        {
            return false;
        }

        try
        {
            PPDS.Cli.Services.Environment.EnvironmentConfirmationService.NormalizeUrl(value);
        }
        catch (PPDS.Cli.Infrastructure.Errors.PpdsException)
        {
            return false;
        }

        var uri = new Uri(value, UriKind.Absolute);
        var host = uri.IdnHost.TrimStart('[').TrimEnd(']');
        return Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6
            && EnvironmentPathPattern.IsMatch(uri.AbsolutePath);
    }

    // The path an environment URL may have: none, or one on-premises organisation segment of ASCII letters, digits,
    // '_', '.' and '-' that starts with a letter or digit, with an optional trailing '/'. So a merged flag
    // (`https://org.crm.dynamics.com/--read-only`), an escaped character or a second segment is refused (#1718).
    private static readonly Regex EnvironmentPathPattern = new(
        @"\A/(?:[A-Za-z0-9][A-Za-z0-9._-]*/?)?\z",
        RegexOptions.CultureInvariant);

    private static bool IsForbiddenInUrlValue(char c) =>
        char.IsWhiteSpace(c)
        || char.IsControl(c)
        || char.GetUnicodeCategory(c) == UnicodeCategory.Format
        || (c != '-' && char.GetUnicodeCategory(c) == UnicodeCategory.DashPunctuation)
        || c is '−' or '➖' or '˗' or '⁻' or '₋';

    /// <summary>
    /// A <c>--log-level</c> value: a level name in any case (Trace, Debug, Information,
    /// Warning, Error, Critical, None) or its single-digit number 0 to 6, with nothing around it.
    /// </summary>
    internal static bool TryParseLogLevelArgument(string value, out LogLevel level)
    {
        level = LogLevel.Warning;
        var isNumber = value.Length == 1 && value[0] is >= '0' and <= '6';
        var isName = value.Length > 0 && value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z');
        return (isNumber || isName) && TryParseLogLevel(value, out level);
    }

    private static bool IsIndex(string value) =>
        value.Length > 0 && value.All(c => c is >= '0' and <= '9')
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static bool IsProfileName(string value) =>
        value.Length <= 30 && ProfileNamePattern.IsMatch(value);

    // The profile store's name rule (ProfileService and `ppds auth create --name`).
    private static readonly Regex ProfileNamePattern = new(
        @"\A[a-zA-Z0-9](?:[a-zA-Z0-9 _-]*[a-zA-Z0-9])?\z",
        RegexOptions.CultureInvariant);

    private static string ValueDescription(string option) => option switch
    {
        ProfileOption => "a profile name (letters, digits, spaces, hyphens or underscores, starting and ending with a letter or digit, at most 30 characters) or index (1 or [1])",
        EnvironmentOption or AllowedEnvOption => "an absolute http or https environment URL with a DNS name or IP address as host, at most one path segment (an organisation name of letters, digits, '.', '_' or '-' that starts with a letter or digit), without credentials, query, fragment or spaces",
        _ => "a log level (Trace, Debug, Information, Warning, Error, Critical, None, or 0 to 6)",
    };

    private static string InvalidValue(string option, string value) =>
        Refusal($"'{option}' needs a value: {ValueDescription(option)}. Got '{Printable(value)}'.");

    // Shows control and other invisible characters as \uXXXX so the refusal names exactly what was received.
    private static string Printable(string value) =>
        string.Concat(value.Select(c =>
            char.IsControl(c) || (char.IsWhiteSpace(c) && c != ' ') || char.GetUnicodeCategory(c) == UnicodeCategory.Format
                ? $"\\u{(int)c:X4}"
                : c.ToString()));

    private static string Normalise(string name) =>
        new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string Refusal(string problem) =>
        $"ppds-mcp-server: {problem} The server did not start. Accepted arguments: {AcceptedArguments}.";
}
