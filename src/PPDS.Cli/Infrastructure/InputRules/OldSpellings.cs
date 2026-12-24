using System.CommandLine;
using System.CommandLine.Parsing;

namespace PPDS.Cli.Infrastructure.InputRules;

/// <summary>
/// The commands and options that 2.0 removed or renamed, with what to use instead (#1792). A command line that still has
/// one is refused with <see cref="Refusal"/> and nothing runs. The list in the upgrade guide
/// (<c>website/docs/guides/upgrade-to-2.0.md</c>) is made from the same table by <see cref="ToMarkdown"/>.
/// </summary>
internal static class OldSpellings
{
    /// <summary>The guide that lists every old spelling.</summary>
    internal const string GuideUrl = "https://joshsmithxrm.github.io/power-platform-developer-suite/docs/guides/upgrade-to-2.0";

    /// <param name="Command">The command that had it, without <c>ppds</c>; empty for a top-level command.</param>
    /// <param name="Names">The option with its aliases, or the name of the subcommand.</param>
    /// <param name="Instead">What to use instead, in whole sentences.</param>
    internal sealed record OldSpelling(string Command, string[] Names, string Instead)
    {
        public bool IsOption => Names[0].StartsWith('-');
    }

    private const string ConfirmEnv = "It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment.";

    internal static readonly IReadOnlyList<OldSpelling> All =
    [
        new("", ["interactive"], "The terminal UI was removed, and `ppds` alone now prints the help. Use PPDS for VS Code, or `ppds query` in a terminal."),
        new("", ["plugintraces"], "Use `plugin-traces`, which works the same."),
        new("", ["environmentvariables"], "Use `environment-variables`, which works the same."),
        new("", ["connectionreferences"], "Use `connection-references`, which works the same."),
        new("", ["importjobs"], "Use `import-jobs`, which works the same."),
        new("api request", ["--confirm"], ConfirmEnv),
        new("custom-apis unregister", ["--force"], "Use `--cascade` to delete its request parameters and response properties as well. `-f` is now short for `--output-format`."),
        new("data-sources unregister", ["--force"], "Use `--cascade` to delete its data providers as well."),
        new("data delete", ["--limit"], "Use `--max-affected`, which works the same: if more records match, nothing is deleted."),
        new("data import", ["--resolve-lookups"], "Leave it out: it never had an effect. A lookup to a record outside the file is sent as before."),
        new("data load", ["--force"], "Use `--skip-unmapped`, which works the same: columns that match no column of the table are left out."),
        new("data update", ["--limit"], "Use `--max-affected`, which works the same: if more records match, nothing is updated."),
        new("forms", ["reorder-fields"],
            "Use `forms reorder-fields-strict` for the order, and `forms add-field`, `forms remove-field` or `forms move-field` to add, remove or move a field."),
        new("metadata", ["table"], "Use `metadata entity`, which has the same subcommands and options."),
        new("metadata", ["column"], "Use `metadata attribute`, which has the same subcommands. In `metadata attribute create`, `--choice` names the global choice to use."),
        new("metadata", ["choice"],
            "Use `metadata optionset`, which has the same subcommands. In `metadata optionset update-option`, `--new-label` is the new label, and `--label` finds the option by its present label."),
        new("metadata attribute create", ["--option-set-name"], "Use `--choice`, which works the same."),
        new("model-driven-app add-copilot", ["--force"], "Use `--ignore-eligibility` to add the Copilot to an app that is reported as unsupported."),
        new("model-driven-app add-copilot", ["--confirm"], ConfirmEnv),
        new("model-driven-app add-table", ["--confirm"], ConfirmEnv),
        new("model-driven-app remove-copilot", ["--confirm"], ConfirmEnv),
        new("model-driven-app remove-table", ["--confirm"], ConfirmEnv),
        new("model-driven-app set-charts", ["--confirm"], ConfirmEnv),
        new("model-driven-app set-forms", ["--confirm"], ConfirmEnv),
        new("model-driven-app set-sitemap-xml", ["--confirm"], ConfirmEnv),
        new("model-driven-app set-views", ["--confirm"], ConfirmEnv),
        new("plugins download assembly", ["--force"], "Use `--overwrite` to replace the file. `-f` is now short for `--output-format`."),
        new("plugins download package", ["--force"], "Use `--overwrite` to replace the file. `-f` is now short for `--output-format`."),
        new("plugins extract", ["--force"], "Use `--overwrite` to replace the file instead of merging into it. `-f` is now short for `--output-format`."),
        new("plugins register image", ["--solution", "-s"], "Leave it out: an image is in the solution of its step."),
        new("plugins register type", ["--solution", "-s"], "Give `--solution` to `plugins register assembly`: a plug-in type is in the solution of its assembly."),
        new("plugins unregister", ["--force"], "Use `--cascade` to delete everything registered under it as well. `-f` is now short for `--output-format`."),
        new("query", ["explain"], "Dataverse runs the SQL itself, so there is no plan to show. Run it with `query sql`."),
        new("query sql", ["--tds"], "Leave it out: SQL always runs this way."),
        new("query sql", ["--show-fetchxml", "--explain"], "There is no replacement: SQL is not translated to FetchXML any more. Without the option, the query runs."),
        new("query sql", ["--dry-run"],
            "SQL only reads now. To see what a change would do without making it, use `data update --dry-run`, `data delete --dry-run` or `data load --dry-run`."),
        new("query sql", ["--confirm"],
            "SQL only reads now. To change records, use `data update`, `data delete` or `data load`. The first two ask before they write: " +
            "preview with `--dry-run`, then give `--reviewed` with the code it prints, or `--force` to skip the question."),
        new("query sql", ["--no-limit"],
            "It only applied to SQL that changes records, and SQL only reads now. `data update` and `data delete` have no limit unless you give `--max-affected`."),
        new("query sql", ["--page", "--paging-cookie"], "Page in the SQL with `ORDER BY ... OFFSET ... ROWS FETCH NEXT ... ROWS ONLY`, or use `query fetch`, which has both options."),
        new("service-endpoints unregister", ["--force"], "Use `--cascade` to delete the steps that use it as well. `-f` is now short for `--output-format`."),
        new("webresources pull", ["--force"], "Use `--overwrite` to replace files that you have edited since the last pull."),
        new("webresources push", ["--force"],
            "It turned off two different checks. Use `--overwrite-conflicts` to push over changes made on the server since the last pull, and " +
            "`--allow-other-environment` to push a folder pulled from another environment; give both only if you mean both."),
    ];

    /// <summary>
    /// A short option that stood for another option on some commands (#1536, #1671). Each short option has one meaning now,
    /// so on these commands it is gone, or it stands for <paramref name="Now"/>.
    /// </summary>
    internal sealed record OldShortOption(string Name, string Was, string? Now, string[] Commands);

    internal static readonly IReadOnlyList<OldShortOption> ShortOptions =
    [
        new("-a", "--include-attributes", null, ["data schema"]),
        new("-c", "--color", null, ["env config", "env type", "org config", "org type"]),
        new("-c", "--config", null, ["plugins clean", "plugins deploy", "plugins diff"]),
        new("-c", "--correlation-id", null, ["plugin-traces related", "plugin-traces timeline"]),
        new("-c", "--count", null, ["query fetch", "query sql"]),
        new("-e", "--entities", "--environment", ["data schema"]),
        new("-e", "--entity", "--environment",
        [
            "data delete", "data load", "data truncate", "data update", "metadata attribute add-option", "metadata attribute create",
            "metadata attribute delete", "metadata attribute remove-option", "metadata attribute update", "metadata attribute update-option",
            "metadata entity add-statusreason", "metadata entity delete", "metadata entity list-statusreasons", "metadata entity remove-statusreason",
            "metadata entity update", "metadata entity update-statusreason", "metadata key create", "metadata key delete", "metadata key reactivate"
        ]),
        new("-f", "--file", "--output-format", ["data load", "deployment-settings sync"]),
        new("-f", "--force", "--output-format", ["query history clear"]),
        new("-i", "--include", null, ["api request"]),
        new("-i", "--input", null, ["plugins extract"]),
        new("-i", "--interval", null, ["import-jobs wait"]),
        new("-l", "--level", null, ["logs tail"]),
        new("-l", "--limit", null, ["query history list"]),
        new("-m", "--include-managed", null, ["solutions list"]),
        new("-m", "--message", null, ["plugin-traces list"]),
        new("-m", "--mode", null, ["data import"]),
        new("-n", "--lines", null, ["logs tail"]),
        new("-n", "--top", null, ["import-jobs list", "plugin-traces list", "plugin-traces related"]),
        new("-o", "--output-format", null, ["data load"]),
        new("-p", "--password", null, ["auth create"]),
        new("-s", "--schema", null, ["data analyze", "data copy", "data export"]),
        new("-s", "--set", null, ["data update"]),
        new("-s", "--show", null, ["env config", "org config"]),
        new("-t", "--tenant", null, ["auth create"]),
        new("-t", "--timeout", null, ["import-jobs wait"]),
        new("-t", "--top", null, ["query fetch", "query history execute", "query sql", "users list"]),
        new("-u", "--user-mapping", null, ["data copy", "data import"]),
        new("-v", "--view", "--verbose",
        [
            "views add-column", "views clear-filter", "views clear-sort", "views get", "views remove-column", "views reorder-columns",
            "views set-fetchxml", "views set-filter", "views set-sort", "views update-column"
        ]),
    ];

    /// <summary>
    /// What to say when a command line that uses a short option with its old meaning is refused. The parser only says what is
    /// missing or left over, because the short option now stands for something else.
    /// </summary>
    internal static IEnumerable<string> MovedShortOptions(ParseResult parseResult)
    {
        var path = CommandPath(parseResult.CommandResult);
        foreach (var old in ShortOptions.Where(option => option.Now is not null && option.Commands.Contains(path, StringComparer.Ordinal)))
        {
            var tokens = parseResult.Tokens;
            var at = Enumerable.Range(0, tokens.Count).FirstOrDefault(i => tokens[i].Type == TokenType.Option && tokens[i].Value == old.Name, -1);
            if (at < 0 || tokens.Any(token => token.Type == TokenType.Option && token.Value == old.Was)) continue;

            // 'metadata entity update account -e account' was complete without -e, and would now run against an environment
            // that happens to be called like the table.
            var repeatsTheTable = old.Was == "--entity" && at + 1 < tokens.Count && Arguments(parseResult.CommandResult)
                .Any(argument => string.Equals(argument.Value, tokens[at + 1].Value, StringComparison.OrdinalIgnoreCase));
            // 'query history clear -f --output-format Json': the value of the second one would count for both.
            var hasNoValue = old.Now != "--verbose" && (at + 1 == tokens.Count || tokens[at + 1].Type != TokenType.Argument);
            if (parseResult.Errors.Count > 0 || repeatsTheTable || hasNoValue) yield return Message(old);
        }
    }

    /// <summary>What was typed as an argument, also before the last command: 'metadata entity account update'.</summary>
    private static IEnumerable<Token> Arguments(SymbolResult? result)
    {
        for (; result is CommandResult command; result = result.Parent)
            foreach (var token in command.Children.OfType<ArgumentResult>().SelectMany(argument => argument.Tokens)) yield return token;
    }

    private static string Message(OldShortOption old) =>
        (old.Now is null ? $"'{old.Name}' is no longer short for '{old.Was}'" : $"'{old.Name}' is short for '{old.Now}' now, not for '{old.Was}'") +
        $". Use '{old.Was}' (see {GuideUrl})";

    /// <summary>The short options that stood for one of <paramref name="options"/> on the command that was typed.</summary>
    internal static IEnumerable<string> ShortNamesOf(CommandResult command, IReadOnlySet<string> options) =>
        ShortOptions.Where(old => options.Contains(old.Was) && old.Commands.Contains(CommandPath(command), StringComparer.Ordinal)).Select(old => old.Name);

    /// <summary>The refusal for <paramref name="name"/> on the command that was typed, or null when it is not an old spelling.</summary>
    internal static string? Refusal(CommandResult command, string name)
    {
        var path = CommandPath(command);
        var old = All.FirstOrDefault(spelling => spelling.Command == path && spelling.Names.Contains(name, StringComparer.Ordinal));
        if (old is not null) return Message(old, name);
        return ShortOptions.FirstOrDefault(option => option.Name == name && option.Commands.Contains(path, StringComparer.Ordinal)) is { } shortOption
            ? Message(shortOption)
            : null;
    }

    internal static string Message(OldSpelling old, string name)
    {
        var where = old.IsOption
            ? $"'{name}' is no longer an option of 'ppds {old.Command}'"
            : $"'{$"ppds {old.Command}".TrimEnd()} {name}' is no longer a command";
        return $"{where}. {old.Instead.Replace('`', '\'').TrimEnd('.')} (see {GuideUrl})";
    }

    /// <summary>The table of short options in the upgrade guide.</summary>
    internal static string ShortOptionsToMarkdown() => string.Join('\n',
    [
        "| Short | Write | On | Now |",
        "|---|---|---|---|",
        .. ShortOptions.Select(old => $"| `{old.Name}` | `{old.Was}` | {string.Join(", ", old.Commands.Select(command => $"`{command}`"))} | " +
            (old.Now is null ? "refused |" : $"`{old.Now}` |"))
    ]);

    /// <summary>The table of the upgrade guide.</summary>
    internal static string ToMarkdown() => string.Join('\n',
    [
        "| Command | Old | What to do |",
        "|---|---|---|",
        .. All.Select(old => $"| `{$"ppds {old.Command}".TrimEnd()}` | {string.Join(", ", old.Names.Select(name => $"`{name}`"))} | {old.Instead} |")
    ]);

    private static string CommandPath(CommandResult command)
    {
        var names = new Stack<string>();
        for (SymbolResult? result = command; result?.Parent is not null; result = result.Parent)
        {
            if (result is CommandResult { Command.Name: var name }) names.Push(name);
        }

        return string.Join(' ', names);
    }
}
