---
title: Upgrade to PPDS 2.0
description: Commands, options and MCP tools that PPDS 2.0 removed or renamed, and what to use instead.
---

# Upgrade to PPDS 2.0

PPDS 2.0 is unreleased. This page lists the commands and options that the CLI removes or renames, and the tools that the MCP server removes. The changelogs of the [CLI](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/src/PPDS.Cli/CHANGELOG.md) and the [MCP server](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/src/PPDS.Mcp/CHANGELOG.md) have every other change.

## Removed and renamed commands and options

A command line that still has one of these is refused before it connects. The message says what to use instead, and the exit code is 3.

<!-- old-spellings:start -->
| Command | Old | What to do |
|---|---|---|
| `ppds` | `interactive` | The terminal UI was removed, and `ppds` alone now prints the help. Use PPDS for VS Code, or `ppds query` in a terminal. |
| `ppds api request` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds custom-apis unregister` | `--force` | Use `--cascade` to delete its request parameters and response properties as well. `-f` is now short for `--output-format`. |
| `ppds data-sources unregister` | `--force` | Use `--cascade` to delete its data providers as well. |
| `ppds data delete` | `--limit` | Use `--max-affected`, which works the same: if more records match, nothing is deleted. |
| `ppds data load` | `--force` | Use `--skip-unmapped`, which works the same: columns that match no column of the table are left out. |
| `ppds data update` | `--limit` | Use `--max-affected`, which works the same: if more records match, nothing is updated. |
| `ppds forms` | `reorder-fields` | Use `forms reorder-fields-strict` for the order, and `forms add-field`, `forms remove-field` or `forms move-field` to add, remove or move a field. |
| `ppds model-driven-app add-copilot` | `--force` | Use `--ignore-eligibility` to add the Copilot to an app that is reported as unsupported. |
| `ppds model-driven-app add-copilot` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app add-table` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app remove-copilot` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app remove-table` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app set-charts` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app set-forms` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app set-sitemap-xml` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds model-driven-app set-views` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds plugins download assembly` | `--force` | Use `--overwrite` to replace the file. `-f` is now short for `--output-format`. |
| `ppds plugins download package` | `--force` | Use `--overwrite` to replace the file. `-f` is now short for `--output-format`. |
| `ppds plugins extract` | `--force` | Use `--overwrite` to replace the file instead of merging into it. `-f` is now short for `--output-format`. |
| `ppds plugins register image` | `--solution`, `-s` | Leave it out: an image is in the solution of its step. |
| `ppds plugins register type` | `--solution`, `-s` | Give `--solution` to `plugins register assembly`: a plug-in type is in the solution of its assembly. |
| `ppds plugins unregister` | `--force` | Use `--cascade` to delete everything registered under it as well. `-f` is now short for `--output-format`. |
| `ppds query` | `explain` | Dataverse runs the SQL itself, so there is no plan to show. Run it with `query sql`. |
| `ppds query sql` | `--tds` | Leave it out: SQL always runs this way. |
| `ppds query sql` | `--show-fetchxml`, `--explain` | There is no replacement: SQL is not translated to FetchXML any more. Without the option, the query runs. |
| `ppds query sql` | `--dry-run` | SQL only reads now. To see what a change would do without making it, use `data update --dry-run`, `data delete --dry-run` or `data load --dry-run`. |
| `ppds query sql` | `--confirm` | SQL only reads now. To change records, use `data update`, `data delete` or `data load`. The first two ask before they write: preview with `--dry-run`, then give `--reviewed` with the code it prints, or `--force` to skip the question. |
| `ppds query sql` | `--no-limit` | It only applied to SQL that changes records, and SQL only reads now. `data update` and `data delete` have no limit unless you give `--max-affected`. |
| `ppds query sql` | `--page`, `--paging-cookie` | Page in the SQL with `ORDER BY ... OFFSET ... ROWS FETCH NEXT ... ROWS ONLY`, or use `query fetch`, which has both options. |
| `ppds service-endpoints unregister` | `--force` | Use `--cascade` to delete the steps that use it as well. `-f` is now short for `--output-format`. |
| `ppds webresources pull` | `--force` | Use `--overwrite` to replace files that you have edited since the last pull. |
| `ppds webresources push` | `--force` | It turned off two different checks. Use `--overwrite-conflicts` to push over changes made on the server since the last pull, and `--allow-other-environment` to push a folder pulled from another environment; give both only if you mean both. |
<!-- old-spellings:end -->

## Removed MCP tools

The MCP server only reads now, with 15 tools. An agent that needs more, or that writes, runs the CLI. A call to a removed tool is refused before anything runs, and the message says what to use instead. `--read-only` is still accepted and changes nothing.

<!-- removed-tools:start -->
| Removed tool | What to do |
|---|---|
| `ppds_connection_references_analyze` | Use `ppds connection-references analyze`. |
| `ppds_connection_references_get` | Use `ppds connection-references get`. |
| `ppds_connection_references_list` | Use `ppds connection-references list`. |
| `ppds_custom_apis_list` | Use `ppds custom-apis list`. |
| `ppds_data_analyze` | Use the tool `ppds_query_sql` to count records and read a few, and `ppds_metadata_entity` for the table's columns. |
| `ppds_data_providers_list` | Use `ppds data-providers list`, and `ppds data-sources list` for the data sources. |
| `ppds_environment_variables_get` | Use `ppds environment-variables get`. |
| `ppds_environment_variables_list` | Use `ppds environment-variables list`. |
| `ppds_environment_variables_set` | Use `ppds environment-variables set`. |
| `ppds_import_jobs_get` | Use `ppds import-jobs get`. |
| `ppds_import_jobs_list` | Use `ppds import-jobs list`. |
| `ppds_metadata_add_column` | Use `ppds metadata attribute create`. |
| `ppds_metadata_add_option_value` | Use `ppds metadata optionset add-option` for a global choice, and `ppds metadata attribute add-option` for a column's own options. |
| `ppds_metadata_create_choice` | Use `ppds metadata optionset create`. |
| `ppds_metadata_create_key` | Use `ppds metadata key create`. |
| `ppds_metadata_create_relationship` | Use `ppds metadata relationship create`. |
| `ppds_metadata_create_table` | Use `ppds metadata entity create`. |
| `ppds_metadata_update_choice` | Use `ppds metadata optionset update`. |
| `ppds_metadata_update_column` | Use `ppds metadata attribute update`. |
| `ppds_metadata_update_relationship` | Use `ppds metadata relationship update`. |
| `ppds_metadata_update_table` | Use `ppds metadata entity update`. |
| `ppds_plugin_traces_delete` | Use `ppds plugin-traces delete`. It deletes by id or by age and has no filter: find the ids with `ppds plugin-traces list`, which has filters. |
| `ppds_service_endpoints_list` | Use `ppds service-endpoints list`. |
| `ppds_web_resources_get` | Use `ppds webresources get`. |
| `ppds_web_resources_list` | Use `ppds webresources list`. |
| `ppds_web_resources_publish` | Use `ppds webresources publish`. |
<!-- removed-tools:end -->
