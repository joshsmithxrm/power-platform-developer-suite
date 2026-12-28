using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// The tools of PPDS.Mcp 1.x that 2.0 removed, with what to use instead. A call to one is refused with
/// <see cref="Refusal"/> before anything runs. The list in the upgrade guide
/// (<c>website/docs/guides/upgrade-to-2.0.md</c>) is made from the same table by <see cref="ToMarkdown"/>.
/// </summary>
internal static class RemovedTools
{
    /// <param name="Name">The name of the tool.</param>
    /// <param name="Instead">What to use instead, in whole sentences.</param>
    internal sealed record RemovedTool(string Name, string Instead);

    internal static readonly IReadOnlyList<RemovedTool> All =
    [
        new("ppds_connection_references_analyze", "Use `ppds connection-references analyze`."),
        new("ppds_connection_references_get", "Use `ppds connection-references get`."),
        new("ppds_connection_references_list", "Use `ppds connection-references list`."),
        new("ppds_custom_apis_list", "Use `ppds custom-apis list`."),
        new("ppds_data_analyze", "Use the tool `ppds_query_sql` to count records and read a few, and `ppds_metadata_entity` for the table's columns."),
        new("ppds_data_providers_list", "Use `ppds data-providers list`, and `ppds data-sources list` for the data sources."),
        new("ppds_environment_variables_get", "Use `ppds environment-variables get`."),
        new("ppds_environment_variables_list", "Use `ppds environment-variables list`."),
        new("ppds_environment_variables_set", "Use `ppds environment-variables set`."),
        new("ppds_import_jobs_get", "Use `ppds import-jobs get`."),
        new("ppds_import_jobs_list", "Use `ppds import-jobs list`."),
        new("ppds_metadata_add_column", "Use `ppds metadata attribute create`."),
        new("ppds_metadata_add_option_value", "Use `ppds metadata optionset add-option` for a global choice, and `ppds metadata attribute add-option` for a column's own options."),
        new("ppds_metadata_create_choice", "Use `ppds metadata optionset create`."),
        new("ppds_metadata_create_key", "Use `ppds metadata key create`."),
        new("ppds_metadata_create_relationship", "Use `ppds metadata relationship create`."),
        new("ppds_metadata_create_table", "Use `ppds metadata entity create`."),
        new("ppds_metadata_update_choice", "Use `ppds metadata optionset update`."),
        new("ppds_metadata_update_column", "Use `ppds metadata attribute update`."),
        new("ppds_metadata_update_relationship", "Use `ppds metadata relationship update`."),
        new("ppds_metadata_update_table", "Use `ppds metadata entity update`."),
        new("ppds_plugin_traces_delete", "Use `ppds plugin-traces delete`. It deletes by id or by age and has no filter: find the ids with `ppds plugin-traces list`, which has filters."),
        new("ppds_service_endpoints_list", "Use `ppds service-endpoints list`."),
        new("ppds_web_resources_get", "Use `ppds webresources get`."),
        new("ppds_web_resources_list", "Use `ppds webresources list`."),
        new("ppds_web_resources_publish", "Use `ppds webresources publish`."),
    ];

    /// <summary>The refusal of a call to <paramref name="tool"/>, or null when it is not a removed tool.</summary>
    internal static PpdsException? Refusal(string tool)
        => All.FirstOrDefault(removed => removed.Name == tool) is { } old
            ? new PpdsException(ErrorCodes.Operation.NotSupported, $"PPDS 2.0 removed this tool; nothing was run. {old.Instead}")
            : null;

    /// <summary>The table of the upgrade guide.</summary>
    internal static string ToMarkdown() => string.Join('\n',
    [
        "| Removed tool | What to do |",
        "|---|---|",
        .. All.Select(old => $"| `{old.Name}` | {old.Instead} |")
    ]);
}
