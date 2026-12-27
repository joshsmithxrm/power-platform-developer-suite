using System.CommandLine;
using System.CommandLine.Invocation;
using PPDS.Cli.Commands.Api;
using PPDS.Cli.Commands.Auth;
using PPDS.Cli.Commands.Forms;
using PPDS.Cli.Commands.Connections;
using PPDS.Cli.Commands.ConnectionReferences;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Commands.DeploymentSettings;
using PPDS.Cli.Commands.Env;
using PPDS.Cli.Commands.EnvironmentVariables;
using PPDS.Cli.Commands.Flows;
using PPDS.Cli.Commands.ImportJobs;
using PPDS.Cli.Commands.Internal;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Commands.Schema;
using PPDS.Cli.Commands.Plugins;
using PPDS.Cli.Commands.PluginTraces;
using PPDS.Cli.Commands.CustomApis;
using PPDS.Cli.Commands.DataProviders;
using PPDS.Cli.Commands.DataSources;
using PPDS.Cli.Commands.ServiceEndpoints;
using PPDS.Cli.Commands.Query;
using PPDS.Cli.Commands.Roles;
using PPDS.Cli.Commands.Serve;
using PPDS.Cli.Commands.Publish;
using PPDS.Cli.Commands.ModelDrivenApps;
using PPDS.Cli.Commands.Views;
using PPDS.Cli.Commands.WebResources;
using PPDS.Cli.Commands.Solutions;
using PPDS.Cli.Commands.Users;
using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.UpdateCheck;
using PPDS.Cli.Commands.Logs;
using PPDS.Dataverse.Diagnostics;

namespace PPDS.Cli;

/// <summary>
/// Entry point for the ppds CLI tool.
/// </summary>
public static class Program
{
    /// <summary>
    /// Arguments that should skip the version header (help/version output).
    /// </summary>
    private static readonly HashSet<string> SkipVersionHeaderArgs = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "-?", "--version", "version"
    };

    public static async Task<int> Main(string[] args)
    {
        RedirectedOutput.UseUtf8();

        // Seed the ambient correlation-id scope before any command runs. Every log line emitted
        // by the CLI, RPC handlers invoked in-process, and Dataverse services will pick this up
        // via CorrelationIdScope.Current. The scope lives for the process lifetime; RPC calls
        // can push nested scopes per method invocation.
        using var correlationScope = CorrelationIdScope.Push(CorrelationIdScope.NewId());

        // Log lines are stamped with the time elapsed on this clock. Start it with the process so
        // the stamp shows real elapsed time (#2028). 'data export', 'data import', 'data copy' and
        // 'data schema' restart it when they create their progress reporter, and 'data copy' with
        // text output restarts it again for its import phase.
        PPDS.Migration.Progress.OperationClock.Start();

        if (args.Length == 0)
        {
            args = ["--help"];
        }

        // A warning on nuget.org for this version is shown by every command, also with --quiet, until the user updates.
        var warned = !StartupUpdateNotifier.IsQuietDaemon(args)
            && VersionWarningNotice.AppliesTo(args)
            && ShowVersionWarning();

        // Explicit quiet daemon validation also skips status/cache/background update I/O.
        // Other commands retain their existing startup diagnostics behavior.
        if (!args.Any(a => SkipVersionHeaderArgs.Contains(a))
            && !StartupUpdateNotifier.IsQuietDaemon(args))
        {
            ErrorOutput.WriteVersionHeader();
            ReadAndDeleteUpdateStatus();

            // Show the last known update, however old the check is (guarded by --quiet)
            if (StartupUpdateNotifier.ShouldShow(args))
            {
                var updateService = new UpdateCheckService();
                var updateMessage = StartupUpdateNotifier.FormatNotification(
                    updateService.GetLastKnownResult(), InstallLocation.Current(InstallLocation.CliPackageId));
                // A warning already says what to update to.
                if (updateMessage != null && !warned)
                {
                    Console.Error.WriteLine(updateMessage);
                }

                // Fire-and-forget background cache refresh for next startup
                updateService.RefreshCacheInBackgroundIfStale(ErrorOutput.Version);
            }
        }

        var rootCommand = CreateRootCommand(Environment.GetEnvironmentVariable("PPDS_INTERNAL") == "1");

        // CommandCancellation handles Ctrl+C: it cancels the CancellationToken that command handlers get via SetAction.

        // ── Invoke / catch section ──────────────────────────────────────────────────────
        // Parse is included in the try so that any unexpected exception during arg-binding
        // (e.g. a type-converter that throws) is caught and rendered as a clean one-liner on
        // stderr rather than a raw stack trace.  System.CommandLine validation errors (e.g.
        // invalid GUID) are surfaced via parseResult.Errors and handled by InvokeAsync's
        // built-in error renderer; we only catch exceptions that leak past that mechanism.
        try
        {
            var parseResult = Parse(rootCommand, args);

            return await InvokeAsync(parseResult);
        }
        catch (Exception ex)
        {
            var debug = args.Any(a => a == "--debug");
            var (error, exitCode) = ExceptionMapper.MapWithExitCode(ex, debug: debug);

            // Never expose stack traces unless --debug is set.  The build-path in stack frames
            // (e.g. D:\a\power-platform-developer-suite\...) leaks CI internals and confuses users.
            if (debug)
            {
                Console.Error.WriteLine(ex.ToString());
            }
            else
            {
                Console.Error.WriteLine($"Error: {error.Message}");
                if (error.Details != null)
                    Console.Error.WriteLine(error.Details);
            }

            return exitCode;
        }
        // ────────────────────────────────────────────────────────────────────────────────
    }

    /// <summary>
    /// Parses a command line. Short options are not bundled: otherwise <c>-environment X</c> would be <c>-e nvironment</c>,
    /// and the command would run against the saved environment (#2121).
    /// </summary>
    internal static ParseResult Parse(RootCommand rootCommand, IReadOnlyList<string> args)
        => rootCommand.Parse(CommandLineChecks.KeepSecretsAsTyped(args), CommandLineChecks.ParserConfiguration());

    /// <summary>
    /// Runs a parsed command line. A value refused by an option value rule (a damaged record id, #1949) ends the run
    /// with <see cref="ExitCodes.InvalidArguments"/> before any command action runs, and so does every other command line
    /// the parser refuses, such as one without a required option.
    /// </summary>
    internal static async Task<int> InvokeAsync(ParseResult parseResult)
    {
        if (OptionValueRules.Refusal(parseResult) is { } refused)
            return refused;

        try
        {
            // The parser's own handler would print a stack trace and exit 1, which means that a part of the work was done.
            var exitCode = await CommandCancellation.InvokeAsync(parseResult, new InvocationConfiguration { EnableDefaultExceptionHandler = false });
            return parseResult.Action is ParseErrorAction ? ExitCodes.InvalidArguments : exitCode;
        }
        catch (Exception ex)
        {
            // A failure outside the command's own error handling, such as a filter file that is not valid JSON.
            var options = parseResult.CommandResult.Command.Options;
            var debug = options.OfType<Option<bool>>().Any(option => option.Name == "--debug" && parseResult.GetValue(option));
            var format = options.OfType<Option<OutputFormat>>().Any(option => parseResult.GetValue(option) == OutputFormat.Json)
                ? OutputFormat.Json
                : OutputFormat.Text;
            var (error, exitCode) = ExceptionMapper.MapWithExitCode(ex, debug: debug);
            ServiceFactory.CreateOutputWriter(format, debug).WriteError(error);
            return exitCode;
        }
    }

    /// <summary>Constructs the command tree without invoking startup or command actions.</summary>
    /// <param name="includeInternal">Whether to register the internal command group.</param>
    internal static RootCommand CreateRootCommand(bool includeInternal)
    {
        var rootCommand = new RootCommand(
            "PPDS CLI - Power Platform Developer Suite command-line tool" + Environment.NewLine +
            Environment.NewLine +
            $"Documentation: {DocsCommand.DocsUrl}");

        // Add command groups
        rootCommand.Subcommands.Add(ApiCommandGroup.Create());
        rootCommand.Subcommands.Add(AuthCommandGroup.Create());
        rootCommand.Subcommands.Add(EnvCommandGroup.Create());
        rootCommand.Subcommands.Add(EnvCommandGroup.CreateOrgAlias()); // 'org' alias for 'env'
        rootCommand.Subcommands.Add(DataCommandGroup.Create());
        rootCommand.Subcommands.Add(PluginsCommandGroup.Create());
        rootCommand.Subcommands.Add(PluginTracesCommandGroup.Create());
        rootCommand.Subcommands.Add(ServiceEndpointsCommandGroup.Create());
        rootCommand.Subcommands.Add(CustomApisCommandGroup.Create());
        rootCommand.Subcommands.Add(DataProvidersCommandGroup.Create());
        rootCommand.Subcommands.Add(DataSourcesCommandGroup.Create());
        rootCommand.Subcommands.Add(MetadataCommandGroup.Create());
        rootCommand.Subcommands.Add(SchemaCommandGroup.Create());
        rootCommand.Subcommands.Add(QueryCommandGroup.Create());
        rootCommand.Subcommands.Add(SolutionsCommandGroup.Create());
        rootCommand.Subcommands.Add(ImportJobsCommandGroup.Create());
        rootCommand.Subcommands.Add(EnvironmentVariablesCommandGroup.Create());
        rootCommand.Subcommands.Add(FlowsCommandGroup.Create());
        rootCommand.Subcommands.Add(ConnectionsCommandGroup.Create());
        rootCommand.Subcommands.Add(ConnectionReferencesCommandGroup.Create());
        rootCommand.Subcommands.Add(DeploymentSettingsCommandGroup.Create());
        rootCommand.Subcommands.Add(UsersCommandGroup.Create());
        rootCommand.Subcommands.Add(RolesCommandGroup.Create());
        rootCommand.Subcommands.Add(ModelDrivenAppCommandGroup.Create());
        rootCommand.Subcommands.Add(ViewsCommandGroup.Create());
        rootCommand.Subcommands.Add(FormsCommandGroup.Create());
        rootCommand.Subcommands.Add(WebResourcesCommandGroup.Create());
        rootCommand.Subcommands.Add(PublishCommandGroup.Create());
        rootCommand.Subcommands.Add(ServeCommand.Create());
        rootCommand.Subcommands.Add(DocsCommand.Create());
        rootCommand.Subcommands.Add(VersionCommand.Create());
        rootCommand.Subcommands.Add(LogsCommandGroup.Create());

        // Internal/debug commands - only visible when PPDS_INTERNAL=1
        if (includeInternal)
        {
            rootCommand.Subcommands.Add(InternalCommandGroup.Create());
        }

        // Prepend [Required] to required option descriptions for scannability
        HelpCustomization.ApplyRequiredOptionStyle(rootCommand);

        // A verb's help shows only the forms the parser accepts, not its parent's lookup argument (#2027)
        HelpCustomization.OmitParentArgumentsFromSubcommandHelp(rootCommand);

        return rootCommand;
    }

    /// <summary>
    /// Writes the last known warning for this version to stderr, and looks for a new one in the background, for the next
    /// command, when the last check is older than a day. Returns whether there was a warning.
    /// </summary>
    private static bool ShowVersionWarning()
    {
        var service = new VersionWarningService();
        var warning = service.GetLastKnown();
        if (warning is not null)
            VersionWarningNotice.Write(warning, InstallLocation.Current(InstallLocation.CliPackageId));

        // Not awaited, so that no command waits for the network. It handles its own failures.
        _ = Task.Run(() => service.RefreshIfStaleAsync());
        return warning is not null;
    }

    /// <summary>
    /// Reads the post-update status file written by the detached wrapper script,
    /// displays the result to the user, and deletes the file. Only the global tool does, because it is the one that was
    /// updated. Any other copy leaves the file for it.
    /// </summary>
    /// <param name="install">How the running CLI is installed; null to look.</param>
    internal static void ReadAndDeleteUpdateStatus(InstallLocation? install = null)
    {
        if ((install ?? InstallLocation.Current(InstallLocation.CliPackageId)).Kind != InstallKind.GlobalTool)
            return;

        try
        {
            var statusPath = CliDataPaths.UpdateStatusFile;

            if (!File.Exists(statusPath))
                return;

            var json = File.ReadAllText(statusPath);
            File.Delete(statusPath);

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            var success = root.TryGetProperty("success", out var s) && s.GetBoolean();
            var version = root.TryGetProperty("targetVersion", out var v) ? v.GetString() : null;

            Console.Error.WriteLine(StartupUpdateNotifier.FormatUpdateStatus(success, version, ErrorOutput.Version));
        }
        catch
        {
            // Status file read/delete failure is not fatal
        }
    }
}
