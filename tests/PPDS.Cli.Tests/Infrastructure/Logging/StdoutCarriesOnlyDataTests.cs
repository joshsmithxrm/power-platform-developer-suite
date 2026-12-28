using System.Text.Json;
using System.Text.RegularExpressions;
using PPDS.Auth;
using PPDS.Auth.Profiles;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Logging;

/// <summary>
/// #2028: stdout carries only a command's data. Log lines (with or without --debug or --verbose)
/// and stack traces belong on stderr, so piped and --output-format json output stays parseable.
/// Each command runs in-process through the real root command with stdout and stderr captured.
/// </summary>
/// <remarks>
/// The pool tries to initialize a GitHub federated profile without an OIDC request URL.
/// The provider throws before requesting a token, giving the logger a real offline failure.
/// </remarks>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class StdoutCarriesOnlyDataTests
{
    private const string FixtureUrl = "https://fixture.example.test";

    // A log line from any of the CLI's log formatters: "[+00:00:01.234] dbug: Category[0] ...",
    // the default console format "dbug: Category[0]", or the daemon's text format "[...] [DBG]".
    private static readonly Regex LogLine = new(
        @"^\s*(\[\+\d{2,}:\d{2}:\d{2}\.\d{3}\]\s+)?(trce|dbug|info|warn|fail|crit):\s|^\[[^\]]+\]\s\[(TRC|DBG|INF|WRN|ERR|CRT)\]",
        RegexOptions.Multiline);

    // A .NET stack frame: "   at Namespace.Type.Method(...)".
    private static readonly Regex StackFrame = new(@"^\s+at\s+\S+\(.*\)", RegexOptions.Multiline);

    private static readonly Regex ElapsedStamp = new(@"\[\+(\d{2,}:\d{2}:\d{2}\.\d{3})\]");

    // Each connected run takes a few seconds (the pool retries the failed sign-in with a back-off),
    // so the matrix is kept to the three log levels a user can ask for and a few commands.
    private static readonly string[] Levels = ["", "--verbose", "--debug"];

    /// <summary>Connected commands checked with text output.</summary>
    public static TheoryData<string, string> TextCommands() => Matrix(
        $"solutions list --environment {FixtureUrl}",
        $"query fetch <fetch><entity|name='account'/></fetch> --environment {FixtureUrl}");

    /// <summary>Connected commands checked with JSON output (web resources is the command of the live report).</summary>
    public static TheoryData<string, string> JsonCommands() => Matrix(
        $"solutions list --environment {FixtureUrl}",
        $"query fetch <fetch><entity|name='account'/></fetch> --environment {FixtureUrl}",
        $"webresources list --environment {FixtureUrl}");

    private static TheoryData<string, string> Matrix(params string[] commands)
    {
        var data = new TheoryData<string, string>();
        foreach (var command in commands)
        {
            foreach (var level in Levels)
            {
                data.Add(command, level);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TextCommands))]
    public async Task ConnectedCommand_TextOutput_PutsNoLogLineOrStackTraceOnStdout(string command, string level)
    {
        var (_, stdout, stderr) = await RunWithFixtureProfile($"{command} {level}");

        Assert.DoesNotMatch(LogLine, stdout);
        Assert.DoesNotMatch(StackFrame, stdout);

        // The failure is still reported, on stderr.
        Assert.Matches(LogLine, stderr);
        if (!level.Contains("--debug", StringComparison.Ordinal))
        {
            // No stack trace at the default and verbose levels, on either stream.
            Assert.DoesNotMatch(StackFrame, stderr);
        }
    }

    [Theory]
    [MemberData(nameof(JsonCommands))]
    public async Task ConnectedCommand_JsonOutput_StdoutParsesAsJson(string command, string level)
    {
        var (_, stdout, stderr) = await RunWithFixtureProfile($"{command} {level} --output-format json");

        Assert.Matches(LogLine, stderr);

        Assert.DoesNotMatch(LogLine, stdout);
        using var document = JsonDocument.Parse(stdout);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.True(document.RootElement.TryGetProperty("success", out _));
    }

    [Fact]
    public async Task Debug_LogLinesGoToStderr_WithAStackTrace_AndARunningElapsedStamp()
    {
        string stdout, stderr;
        try
        {
            // Put the process-wide clock back in its never-started state, so the stamp check below
            // cannot pass because some earlier test started it: the command itself must start it.
            OperationClock.UseTimeProvider(new SteppingTimeProvider());
            Assert.Equal(TimeSpan.Zero, OperationClock.Elapsed);

            (_, stdout, stderr) = await RunWithFixtureProfile($"solutions list --environment {FixtureUrl} --debug");
        }
        finally
        {
            OperationClock.UseTimeProvider(TimeProvider.System);
        }

        Assert.DoesNotMatch(LogLine, stdout);

        // The debug trail is on stderr, and the failure's stack trace is available there at debug level.
        Assert.Matches(new Regex(@"^\[\+\d{2,}:\d{2}:\d{2}\.\d{3}\] dbug: ", RegexOptions.Multiline), stderr);
        Assert.Matches(StackFrame, stderr);

        // The elapsed-time stamp comes from a started clock; a clock that was never started stays at zero.
        var stamps = ElapsedStamp.Matches(stderr).Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(stamps);
        Assert.Contains(stamps, s => s != "00:00:00.000");
    }

    /// <summary>
    /// The command runs above reach one console sink. This check covers every other place a
    /// console logger is added in the CLI or the MCP server: each must send all levels to stderr.
    /// </summary>
    [Fact]
    public void EveryConsoleLoggerInTheCliAndMcpServer_SendsEveryLevelToStderr()
    {
        var root = PathHelpers.RepoRoot();
        var checkedCalls = new List<string>();
        var violations = new List<string>();

        foreach (var project in new[] { "PPDS.Cli", "PPDS.Mcp" })
        {
            var projectDir = Path.Combine(root, "src", project);
            var files = Directory.GetFiles(projectDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "obj" or "bin"));

            foreach (var file in files)
            {
                foreach (var (line, hasThreshold) in ScanConsoleLoggerCalls(File.ReadAllText(file)))
                {
                    var location = $"{Path.GetRelativePath(root, file)}:{line}";
                    checkedCalls.Add(location);
                    if (!hasThreshold)
                        violations.Add(location);
                }
            }
        }

        // The CLI's connected-command logger and the MCP server's host logger.
        Assert.True(checkedCalls.Count >= 2, $"Expected to find the known console loggers; found: {string.Join(", ", checkedCalls)}");
        Assert.True(violations.Count == 0,
            "A console logger without 'LogToStandardErrorThreshold = LogLevel.Trace' writes log lines to stdout, " +
            $"which carries only data (#2028):\n{string.Join("\n", violations)}");
    }

    /// <summary>
    /// The scan reads each call's own argument list, so a call without the threshold is flagged
    /// even when the next call, which has it, follows directly.
    /// </summary>
    [Fact]
    public void ConsoleLoggerScan_FlagsACallWithoutTheThreshold_BeforeACallThatHasIt()
    {
        const string source = """
            services.AddLogging(builder =>
            {
                builder.AddSimpleConsole(o => o.SingleLine = true);
                builder.AddConsole(options =>
                {
                    options.FormatterName = "elapsed";
                    options.LogToStandardErrorThreshold = LogLevel.Trace;
                });
                builder.AddJsonConsole();
                // builder.AddConsole(); a comment is not a call
            });
            """;

        var calls = ScanConsoleLoggerCalls(source);

        Assert.Equal([(3, false), (4, true), (9, false)], calls);
    }

    private static readonly Regex AddConsoleCall = new(@"\.Add(Simple|Json|Systemd)?Console\(");

    /// <summary>
    /// Finds each console-logger call in C# source (skipping commented-out lines) and reports its
    /// line and whether its own argument list, up to the matching closing parenthesis, sets
    /// <c>LogToStandardErrorThreshold = LogLevel.Trace</c>.
    /// </summary>
    private static List<(int Line, bool HasThreshold)> ScanConsoleLoggerCalls(string text)
    {
        var calls = new List<(int, bool)>();
        foreach (Match match in AddConsoleCall.Matches(text))
        {
            var lineStart = text.LastIndexOf('\n', Math.Max(match.Index - 1, 0)) + 1;
            if (text[lineStart..match.Index].TrimStart().StartsWith("//", StringComparison.Ordinal))
                continue;

            // From the opening parenthesis to its matching closing one.
            var open = match.Index + match.Length - 1;
            var depth = 0;
            var close = text.Length;
            for (var i = open; i < text.Length; i++)
            {
                if (text[i] == '(')
                {
                    depth++;
                }
                else if (text[i] == ')' && --depth == 0)
                {
                    close = i;
                    break;
                }
            }

            var arguments = text[(open + 1)..close];
            var line = text[..match.Index].Count(c => c == '\n') + 1;
            calls.Add((line, arguments.Contains("LogToStandardErrorThreshold = LogLevel.Trace", StringComparison.Ordinal)));
        }

        return calls;
    }

    [Fact]
    public async Task LocalCommand_JsonOutput_StdoutParsesAsJson()
    {
        // 'auth list' takes no log-level option; it is here as a command that prints data without connecting.
        var (exit, stdout, _) = await RunWithFixtureProfile("auth list --output-format json");

        Assert.Equal(0, exit);
        Assert.DoesNotMatch(LogLine, stdout);
        using var document = JsonDocument.Parse(stdout);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
    }

    /// <summary>
    /// A command that succeeds and prints data writes the same parseable JSON to stdout at every log
    /// level. 'data analyze' reads only the schema file, so it needs no profile or connection.
    /// </summary>
    [Fact]
    public async Task SuccessfulCommand_JsonOutput_IsTheSameDataAtEveryLogLevel()
    {
        const string schemaXml = """
            <entities>
              <entity name="account" primaryidfield="accountid" primarynamefield="name">
                <fields>
                  <field name="accountid" type="uniqueidentifier" primaryKey="true" />
                  <field name="name" type="string" />
                </fields>
              </entity>
              <entity name="contact" primaryidfield="contactid" primarynamefield="fullname">
                <fields>
                  <field name="contactid" type="uniqueidentifier" primaryKey="true" />
                  <field name="fullname" type="string" />
                  <field name="accountid" type="lookup" lookupType="account" />
                </fields>
              </entity>
            </entities>
            """;

        var directory = Path.Combine(Path.GetTempPath(), $"ppds-2028-analyze-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            var schemaPath = Path.Combine(directory, "schema.xml");
            await File.WriteAllTextAsync(schemaPath, schemaXml);

            string? defaultStdout = null;
            foreach (var level in Levels)
            {
                // Separate tokens, not a split command line: the temporary path may contain spaces.
                var args = new List<string> { "data", "analyze", "--schema", schemaPath, "--output-format", "json" };
                if (level.Length > 0)
                    args.Add(level);

                var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: false).Parse(args.ToArray());
                Assert.Empty(parsed.Errors);

                var (exit, stdout, _) = await InvokeCaptured(parsed);

                Assert.Equal(0, exit);
                Assert.DoesNotMatch(LogLine, stdout);
                using var document = JsonDocument.Parse(stdout);
                Assert.Equal(2, document.RootElement.GetProperty("data").GetProperty("entityCount").GetInt32());
                var entities = document.RootElement.GetProperty("data").GetProperty("tiers").EnumerateArray()
                    .SelectMany(t => t.GetProperty("entities").EnumerateArray())
                    .Select(e => e.GetString()!)
                    .ToArray();
                Assert.Equal(new[] { "account", "contact" }, entities);

                // The first level is the default; the others must print exactly the same text, except the time.
                var time = document.RootElement.GetProperty("timestamp").GetRawText();
                Assert.Contains(time, stdout);
                stdout = stdout.Replace(time, "\"<time>\"");
                defaultStdout ??= stdout;
                Assert.True(
                    string.Equals(defaultStdout, stdout, StringComparison.Ordinal),
                    $"stdout with '{level}' differs from the default output.\nDefault:\n{defaultStdout}\nActual:\n{stdout}");
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Moves forward one second on every read, so a started <see cref="OperationClock"/> always shows
    /// a nonzero elapsed time without depending on real time. Reads can come from several threads.
    /// </summary>
    private sealed class SteppingTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.TicksPerSecond);
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunWithFixtureProfile(string commandLine)
    {
        var configDirectory = Path.Combine(Path.GetTempPath(), $"ppds-2028-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configDirectory);
        string[] variables = [ProfilePaths.ConfigDirEnvVar, EnvironmentVariableAuth.ClientIdVar,
            EnvironmentVariableAuth.ClientSecretVar, EnvironmentVariableAuth.TenantIdVar,
            EnvironmentVariableAuth.EnvironmentUrlVar, "ACTIONS_ID_TOKEN_REQUEST_URL"];
        var previous = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in variables)
                Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, configDirectory);

            // Federated auth needs no credential store. Clearing the OIDC URL above
            // makes initialization fail locally even when this test runs in GitHub Actions.
            var collection = new ProfileCollection();
            collection.Add(
                new AuthProfile
                {
                    Index = 1,
                    Name = "offline-fixture",
                    AuthMethod = AuthMethod.GitHubFederated,
                    ApplicationId = "00000000-0000-0000-0000-000000000002",
                    TenantId = "00000000-0000-0000-0000-000000000001",
                },
                setAsActive: true);
            using (var store = new ProfileStore(Path.Combine(configDirectory, "profiles.json")))
            {
                await store.SaveAsync(collection);
            }

            var args = commandLine
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(a => a.Replace('|', ' '))
                .ToArray();
            var parsed = PPDS.Cli.Program.CreateRootCommand(includeInternal: false).Parse(args);
            Assert.Empty(parsed.Errors);

            return await InvokeCaptured(parsed);
        }
        finally
        {
            foreach (var (name, value) in previous)
                Environment.SetEnvironmentVariable(name, value);
            try
            {
                Directory.Delete(configDirectory, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of the temporary folder.
            }
        }
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> InvokeCaptured(System.CommandLine.ParseResult parsed)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var oldOut = Console.Out;
        var oldError = Console.Error;
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await parsed.InvokeAsync();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldError);
        }
    }
}
