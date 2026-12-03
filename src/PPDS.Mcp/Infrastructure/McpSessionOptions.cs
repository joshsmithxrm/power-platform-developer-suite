using System.Diagnostics.CodeAnalysis;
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
    /// When true, DML and guarded form mutations are rejected. Other domains retain their existing guards.
    /// </summary>
    public bool ReadOnly { get; set; }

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
        "--profile <name>, --environment <url>, --allowed-env <url> (repeatable), --read-only, " +
        "--log-level <level> (or --log-level=<level>; Trace, Debug, Information, Warning, Error, Critical, None), --version";

    private const string ProfileOption = "--profile";
    private const string EnvironmentOption = "--environment";
    private const string AllowedEnvOption = "--allowed-env";
    private const string ReadOnlySwitch = "--read-only";
    private const string LogLevelOption = "--log-level";
    private const string VersionSwitch = "--version";

    private static readonly string[] KnownNames =
    {
        ProfileOption, EnvironmentOption, AllowedEnvOption, ReadOnlySwitch, LogLevelOption, VersionSwitch,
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
    /// Parses command-line arguments into session options. Every argument must be one the
    /// server accepts, spelled exactly (see <see cref="AcceptedArguments"/>); anything else
    /// is refused, so that a misspelled <c>--read-only</c> can never start a writable server
    /// (#1718). Refused: an unknown or differently cased option, a positional argument, a
    /// value given to <c>--read-only</c> or <c>--version</c>, a <c>--name=value</c> form other
    /// than <c>--log-level=</c>, a missing or empty value, a value that begins with <c>-</c>
    /// (<c>--profile --read-only</c>, <c>--allowed-env -read-only</c>), a log level that is not a level name, and a repeat of
    /// any argument except <c>--allowed-env</c>. Parsing stops at the first refused argument.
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

                if (!TryParseLogLevel(arg.Substring(LogLevelOption.Length + 1), out var level))
                {
                    error = Refusal($"'{arg}' is not a log level.");
                    return false;
                }

                result.MinimumLogLevel = level;
                continue;
            }

            switch (arg)
            {
                case ReadOnlySwitch:
                case VersionSwitch:
                    if (!seen.Add(arg))
                    {
                        error = Refusal($"'{arg}' is given more than once.");
                        return false;
                    }

                    if (arg == ReadOnlySwitch)
                    {
                        result.ReadOnly = true;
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

                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        error = Refusal($"'{arg}' needs a value ({ValueDescription(arg)}).");
                        return false;
                    }

                    // No profile name (it must start with a letter or digit), environment URL or
                    // log level begins with a dash, so a value that does is a misplaced option:
                    // `--allowed-env -read-only` must not start a writable server.
                    if (args[i + 1].StartsWith("-", StringComparison.Ordinal))
                    {
                        error = Refusal(
                            $"'{arg}' needs a value ({ValueDescription(arg)}), but '{args[i + 1]}' begins with '-' and looks like an option.");
                        return false;
                    }

                    var value = args[++i];
                    switch (arg)
                    {
                        case ProfileOption:
                            result.Profile = value;
                            break;
                        case EnvironmentOption:
                            result.Environment = value;
                            break;
                        case AllowedEnvOption:
                            result.AllowedEnvironments.Add(value);
                            break;
                        default:
                            if (!TryParseLogLevel(value, out var level))
                            {
                                error = Refusal($"'{value}' is not a log level for '{LogLevelOption}'.");
                                return false;
                            }

                            result.MinimumLogLevel = level;
                            break;
                    }

                    continue;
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
            return name is ReadOnlySwitch or VersionSwitch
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

    private static string ValueDescription(string option) => option switch
    {
        ProfileOption => "a profile name or index",
        EnvironmentOption => "an environment URL",
        AllowedEnvOption => "an environment URL",
        _ => "a log level",
    };

    private static string Normalise(string name) =>
        new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string Refusal(string problem) =>
        $"ppds-mcp-server: {problem} The server did not start. Accepted arguments: {AcceptedArguments}.";
}
