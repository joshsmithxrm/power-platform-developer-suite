using System.CommandLine;
using PPDS.Dataverse.BulkOperations;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Data command group for export, import, copy, and analyze operations.
/// </summary>
public static class DataCommandGroup
{
    /// <summary>
    /// Test seam for the typed confirmation of <c>data create</c>, <c>data delete</c>, <c>data update</c> and <c>data truncate</c>: whether stdin is redirected.
    /// Production always uses <see cref="Console.IsInputRedirected"/>.
    /// </summary>
    internal static Func<bool> IsInputRedirected { get; set; } = () => Console.IsInputRedirected;

    /// <summary>
    /// Profile option for specifying which authentication profile(s) to use.
    /// Supports comma-separated names for pooling: --profile app1,app2,app3
    /// </summary>
    public static readonly Option<string?> ProfileOption = new("--profile", "-p")
    {
        Description = "Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota."
    };

    /// <summary>
    /// Environment option for overriding the profile's bound environment.
    /// </summary>
    public static readonly Option<string?> EnvironmentOption = new("--environment", "-e", "-env")
    {
        Description = "Override the environment URL. Takes precedence over profile's bound environment."
    };

    /// <summary>
    /// Creates the 'data' command group with all subcommands.
    /// </summary>
    public static Command Create()
    {
        var command = new Command("data", "Data operations: export, import, copy, analyze, schema, users, load, create, update, delete, truncate");

        command.Subcommands.Add(ExportCommand.Create());
        command.Subcommands.Add(ImportCommand.Create());
        command.Subcommands.Add(CopyCommand.Create());
        command.Subcommands.Add(AnalyzeCommand.Create());
        command.Subcommands.Add(SchemaCommand.Create());
        command.Subcommands.Add(UsersCommand.Create());
        command.Subcommands.Add(LoadCommand.Create());
        command.Subcommands.Add(CreateCommand.Create());
        command.Subcommands.Add(UpdateCommand.Create());
        command.Subcommands.Add(DeleteCommand.Create());
        command.Subcommands.Add(TruncateCommand.Create());

        return command;
    }

    /// <summary>What <c>--set</c> of <c>data create</c> and <c>data update</c> takes.</summary>
    internal const string SetSyntax =
        "Field values to set: field=value pairs separated by commas. A value with no comma and no double quote is written as is; " +
        "otherwise wrap the whole value in double quotes and double each quote in it (name=\"Smith, \"\"Jr\"\"\"). Each value must be " +
        "in its column's form (numbers as 1234.5, a date and time as 2024-01-15T09:30:00Z, a date only as 2024-01-15, a choice as its number, a lookup as the record's GUID); " +
        "anything else is refused before any record is read or written. A lookup that can point to several tables, such as a customer or owner, needs " +
        "the table before the GUID: customerid=account:<GUID>.";

    /// <summary>Creates the required <c>--entity</c> of a command that writes records.</summary>
    internal static Option<string> CreateEntityOption()
    {
        var option = new Option<string>("--entity")
        {
            Description = "Target entity logical name",
            Required = true
        };
        option.Validators.Add(result =>
        {
            var value = result.GetValue(option);
            if (string.IsNullOrWhiteSpace(value))
            {
                result.AddError("Entity name is required");
            }
            else if (value.Contains(' '))
            {
                result.AddError("Entity name must be a valid logical name (no spaces)");
            }
        });
        return option;
    }

    /// <summary>Creates <c>--bypass-plugins</c>; <see cref="ParseBypassPlugins"/> reads its value.</summary>
    internal static Option<string?> CreateBypassPluginsOption()
    {
        var option = new Option<string?>("--bypass-plugins")
        {
            Description = "Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)"
        };
        option.AcceptOnlyFromAmong("sync", "async", "all");
        return option;
    }

    /// <summary>Creates <c>--bypass-flows</c>.</summary>
    internal static Option<bool> CreateBypassFlowsOption() => new("--bypass-flows")
    {
        Description = "Bypass Power Automate flow triggers",
        DefaultValueFactory = _ => false
    };

    /// <summary>
    /// Parses the --bypass-plugins option value to CustomLogicBypass enum.
    /// </summary>
    /// <param name="value">The option value: "sync", "async", "all", or null.</param>
    /// <returns>The corresponding CustomLogicBypass value.</returns>
    internal static CustomLogicBypass ParseBypassPlugins(string? value)
    {
        return value?.ToLowerInvariant() switch
        {
            "sync" => CustomLogicBypass.Synchronous,
            "async" => CustomLogicBypass.Asynchronous,
            "all" => CustomLogicBypass.All,
            _ => CustomLogicBypass.None
        };
    }
}
