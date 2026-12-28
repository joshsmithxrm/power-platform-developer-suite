---
title: Upgrade to PPDS 2.0
description: How to update to PPDS 2.0 and go back, what your scripts must change, and what was removed or renamed.
---

# Upgrade to PPDS 2.0

This page says how to update and go back, which writes need a confirmation and which commands give another result. It lists the commands and options that the CLI removes or renames, the tools that the MCP server removes, what changes for new plug-in registration files, and which types the .NET libraries no longer have. The [changelog](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/CHANGELOG.md) has every other change.

## Update, and go back if you need to

```bash
dotnet tool update --global PPDS.Cli
```

For the MCP server, use `PPDS.Mcp` instead. On Linux and macOS, do not use `ppds version --update` in 1.x: the script it starts has a fault, so nothing is updated, and the command does not tell you.

Your profiles, saved secrets, query history and the labels, types and colors of your environments stay. A profile that signs in through the browser or with a device code may ask you to sign in again.

**One setting is lost.** `safety_settings` in `environments.json`, such as `max_result_rows`, belonged to the old SQL engine. PPDS 2.0 ignores it, and removes it from every environment in the file the next time it saves the file. Copy the file first if you may go back and need it.

**To go back,** name the version and allow the downgrade. Without `--allow-downgrade`, the command refuses a lower version:

```bash
dotnet tool update --global PPDS.Cli --version 1.4.3 --allow-downgrade
```

If your .NET SDK does not know that option, run `dotnet tool uninstall --global PPDS.Cli` and then `dotnet tool install --global PPDS.Cli --version 1.4.3`. The last MCP server before 2.0 is `PPDS.Mcp` 1.2.2.

## Writes to production need `--confirm-env`

:::caution[Pipelines that write to production stop until you change them]
Every command that writes to Dataverse now writes to a protected environment only after you confirm its address. This includes `solutions import`, `publish`, `plugins deploy` and the `data` commands that write.
:::

Add `--confirm-env` with the full URL of the environment:

```bash
# Before
ppds solutions import MySolution.zip --environment "$URL"

# Now
ppds solutions import MySolution.zip --environment "$URL" --confirm-env "$URL"
```

The option does no harm where it is not needed, so one pipeline can use it for every environment.

**Which environments are protected:**

| Environment | Protected |
|---|---|
| You saved a type with `ppds env config <url> --type <type>` | Only if the type is `Production` or `Unknown` |
| No saved type, and Dataverse reports a sandbox, developer or trial environment | No |
| No saved type, and Dataverse reports anything else or does not answer | Yes |

Without a saved type, a command that cannot connect to the environment writes nothing and exits 4, so check the address.

A build machine normally has no saved types, so there the type that Dataverse reports decides. A `protection` in `environments.json` goes before the type.

**What happens without the option:**

- At a terminal, the command asks you to type the address.
- In a script or a build job, it exits 11 and writes nothing. The same happens when `--confirm-env` names another environment.
- `--dry-run` needs no confirmation. `--force` does not replace it.
- For `data update` and `data delete`, `--reviewed` with the code of a dry run also confirms the environment.
- `data copy` needs only the target confirmed.

## Commands that give another result

These command lines are still accepted, but they do something else than in 1.x. Check your scripts for them.

| Command | Before | Now | To get the old result |
|---|---|---|---|
| `solutions import` of a managed solution | Replaced unmanaged customizations in the target | Keeps them | Add `--overwrite` |
| `solutions import` | Asked Dataverse to activate the classic workflows in the solution | Does not ask | Add `--publish-workflows` |
| `query sql` | Returned every row | Returns at most 5,000 rows, unless the statement has its own `TOP` or `FETCH` | Add `--top` with a higher number |
| `data load`, `data update`, `data delete`, `data truncate`, `data copy` | Went on after a record failed | Stop at the first error | Add `--continue-on-error` |

An unmanaged solution still replaces the components it contains, with or without `--overwrite`.

When the limit cuts the result of `query sql`, the output says so. With `-f csv` the command then fails with exit code 2 and writes no rows, because a CSV file cannot show that it is incomplete.

When a `data` command stops at an error, some records are already written. `data load`, `data update` and `data copy` send records in batches, and without `--continue-on-error` one refused record fails its whole batch.

## Removed and renamed commands and options

A command line that still has one of these is refused before it connects. The message says what to use instead, and the exit code is 3.

<!-- old-spellings:start -->
| Command | Old | What to do |
|---|---|---|
| `ppds` | `interactive` | The terminal UI was removed, and `ppds` alone now prints the help. Use PPDS for VS Code, or `ppds query` in a terminal. |
| `ppds` | `plugintraces` | Use `plugin-traces`, which works the same. |
| `ppds` | `environmentvariables` | Use `environment-variables`, which works the same. |
| `ppds` | `connectionreferences` | Use `connection-references`, which works the same. |
| `ppds` | `importjobs` | Use `import-jobs`, which works the same. |
| `ppds api request` | `--confirm` | It did not say which environment was meant. Use `--confirm-env <url>` with the full URL of the environment. |
| `ppds custom-apis unregister` | `--force` | Use `--cascade` to delete its request parameters and response properties as well. `-f` is now short for `--output-format`. |
| `ppds data-sources unregister` | `--force` | Use `--cascade` to delete its data providers as well. |
| `ppds data delete` | `--limit` | Use `--max-affected`, which works the same: if more records match, nothing is deleted. |
| `ppds data import` | `--resolve-lookups` | Leave it out: it never had an effect. A lookup to a record outside the file is sent as before. |
| `ppds data load` | `--force` | Use `--skip-unmapped`, which works the same: columns that match no column of the table are left out. |
| `ppds data update` | `--limit` | Use `--max-affected`, which works the same: if more records match, nothing is updated. |
| `ppds forms` | `reorder-fields` | Use `forms reorder-fields-strict` for the order, and `forms add-field`, `forms remove-field` or `forms move-field` to add, remove or move a field. |
| `ppds metadata` | `table` | Use `metadata entity`, which has the same subcommands and options. |
| `ppds metadata` | `column` | Use `metadata attribute`, which has the same subcommands. In `metadata attribute create`, `--choice` names the global choice to use. |
| `ppds metadata` | `choice` | Use `metadata optionset`, which has the same subcommands. In `metadata optionset update-option`, `--new-label` is the new label, and `--label` finds the option by its present label. |
| `ppds metadata attribute create` | `--option-set-name` | Use `--choice`, which works the same. |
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

## New plug-in registration files

`ppds plugins extract` gives a new `registrations.json` registration version 2.0. It was 1.0. A file that exists keeps its version, also when you replace it with `--overwrite`.

:::caution[If your pipeline creates the file on every run]
Such a pipeline now gets a 2.0 file each time. Its next `ppds plugins deploy` **resets settings that the file leaves out**. Under 1.0 they stayed as they were in Dataverse.
:::

| | Version 1.0 | Version 2.0 |
|---|---|---|
| A setting that the file leaves out, such as a filter or a description | Stays as it is in Dataverse | Is reset to the PPDS default |
| `plugins diff` | Compares few of the settings that the file leaves out | Compares all settings except secure configuration |
| `--clean` | Deletes steps that are not in the file | Deletes only images that are not in the file |
| A step that is not in the file | Does not change the exit code | The deploy exits 1 until you remove the step with `ppds plugins unregister step` |

Secure configuration that the file leaves out stays as it is in both versions.

Two settings need attention under 2.0:

- **`canUseReadOnlyConnection`** cannot change after a step is created. If it is on in Dataverse and the file leaves it out, the deploy is refused and nothing is written. Put `"canUseReadOnlyConnection": true` on the step.
- **`canBeBypassed`** is set to false when the file leaves it out, as Dataverse does for a new step. Prerelease versions of the CLI set it to true. If you already have a 2.0 file and want true, put `"canBeBypassed": true` on the step.

**To keep the old behaviour,** add the option to the command that creates the file:

```bash
ppds plugins extract --input MyPlugins.dll --output registrations.json --registration-version 1.0
```

**To move to 2.0,** run `ppds plugins deploy --config registrations.json --dry-run` first. It lists what would change. Put each setting that you want to keep into the plug-in's attributes or into the file.

## Short options with one meaning

A short option such as `-e` used to stand for different options on different commands. Now each has one meaning everywhere: `-e` is always `--environment`, `-f` is always `--output-format`, `-t` is always `--type`. On the commands below it stood for something else. Write the long option there: it has not changed and also works with older versions.

A command line that still uses the old meaning is refused before it connects, also where the short option now stands for something else.

**There is one exception.** `data schema --entities account -e contact` asked for two tables. Now it asks for one table and names the environment `contact`, which is a complete command line, so it is not refused. Write `--entities account,contact`.

<!-- old-short-options:start -->
| Short | Write | On | Now |
|---|---|---|---|
| `-a` | `--include-attributes` | `data schema` | refused |
| `-c` | `--color` | `env config`, `env type`, `org config`, `org type` | refused |
| `-c` | `--config` | `plugins clean`, `plugins deploy`, `plugins diff` | refused |
| `-c` | `--correlation-id` | `plugin-traces related`, `plugin-traces timeline` | refused |
| `-c` | `--count` | `query fetch`, `query sql` | refused |
| `-e` | `--entities` | `data schema` | `--environment` |
| `-e` | `--entity` | `data delete`, `data load`, `data truncate`, `data update`, `metadata attribute add-option`, `metadata attribute create`, `metadata attribute delete`, `metadata attribute remove-option`, `metadata attribute update`, `metadata attribute update-option`, `metadata entity add-statusreason`, `metadata entity delete`, `metadata entity list-statusreasons`, `metadata entity remove-statusreason`, `metadata entity update`, `metadata entity update-statusreason`, `metadata key create`, `metadata key delete`, `metadata key reactivate` | `--environment` |
| `-f` | `--file` | `data load`, `deployment-settings sync` | `--output-format` |
| `-f` | `--force` | `query history clear` | `--output-format` |
| `-i` | `--include` | `api request` | refused |
| `-i` | `--input` | `plugins extract` | refused |
| `-i` | `--interval` | `import-jobs wait` | refused |
| `-l` | `--level` | `logs tail` | refused |
| `-l` | `--limit` | `query history list` | refused |
| `-m` | `--include-managed` | `solutions list` | refused |
| `-m` | `--message` | `plugin-traces list` | refused |
| `-m` | `--mode` | `data import` | refused |
| `-n` | `--lines` | `logs tail` | refused |
| `-n` | `--top` | `import-jobs list`, `plugin-traces list`, `plugin-traces related` | refused |
| `-o` | `--output-format` | `data load` | refused |
| `-p` | `--password` | `auth create` | refused |
| `-s` | `--schema` | `data analyze`, `data copy`, `data export` | refused |
| `-s` | `--set` | `data update` | refused |
| `-s` | `--show` | `env config`, `org config` | refused |
| `-t` | `--tenant` | `auth create` | refused |
| `-t` | `--timeout` | `import-jobs wait` | refused |
| `-t` | `--top` | `query fetch`, `query history execute`, `query sql`, `users list` | refused |
| `-u` | `--user-mapping` | `data copy`, `data import` | refused |
| `-v` | `--view` | `views add-column`, `views clear-filter`, `views clear-sort`, `views get`, `views remove-column`, `views reorder-columns`, `views set-fetchxml`, `views set-filter`, `views set-sort`, `views update-column` | `--verbose` |
<!-- old-short-options:end -->

## Special characters in saved output on Windows

On Windows, output that you save or pipe is now UTF-8 without a byte order mark. Before, it used the old code page of the console. A character that this code page lacks, such as `€`, was lost: it became `?`. The console window looks the same as before, and Linux and macOS do not change.

**To save output to a file, use `--output <file>`.** It is right in every shell and needs no setting:

- `forms get --raw`, `views get --raw` and `model-driven-app sitemap --raw`
- `query sql -f csv` and `query fetch -f csv`

It does not replace a file that exists.

**If you use `>`, a pipe or a variable in PowerShell, set this once in a session first:**

```powershell
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
```

Without it, PowerShell still reads the output in the old code page. `Größe` then becomes `Gr├╢├ƒe`, where it was right before:

| You use | Windows PowerShell 5.1 | PowerShell 7 |
|---|---|---|
| `ppds ... > file` | Needs the setting | Right without it from 7.4 |
| `ppds ... \| Set-Content file` | Needs the setting and `Set-Content -Encoding utf8` | Needs the setting |
| `ppds ... \| <another program>` | Needs the setting and `$OutputEncoding = [Text.UTF8Encoding]::new()` | Right without it from 7.4 |
| `ppds ... \| <a PowerShell command>` | Needs the setting | Needs the setting |
| `$text = ppds ...` | Needs the setting | Needs the setting |

To have it in every session, put the line in your PowerShell profile (`$PROFILE`). It applies to every program that you start from PowerShell. `ppds` does not change this setting for you, because it would stay changed after the command has ended.

JSON output (`-f json`) is also right without the setting, because it writes these characters as `\u` escapes. In cmd and Git Bash there is nothing to set.

**A text file that is not valid UTF-8 is refused**, with exit code 3. This applies to files that a command stores, sends or runs, such as those for `forms set-xml`, `model-driven-app set-sitemap-xml`, `views set-fetchxml`, `api request --body-file`, `query sql --file` and `plugins deploy --config`. `webresources push` then sends nothing and names the files. Before, each damaged character was replaced without a message. Save such a file as UTF-8. A UTF-16 file with a byte order mark, such as one that `>` writes in Windows PowerShell 5.1, is still read.

Without `$OutputEncoding = [Text.UTF8Encoding]::new()`, Windows PowerShell 5.1 replaces `ö` and `€` with `?` when it pipes text into a program, so `ppds` cannot notice it. Set it, or use `--file` instead of `--stdin`.

## JSON output in one format

With `--output-format json`, every command writes the same envelope, and `data` holds its result:

```json
{ "version": "2.0", "success": true, "data": { "deletedCount": 3 }, "timestamp": "2026-12-22T12:00:00Z" }
```

`version` was `1.0`. It goes up only when a field is removed or changes its type, which only a new major version of the CLI does.

These commands wrote their fields without the envelope. **Read them from `data` now:**

- `data analyze`, `data delete`, `data load`, `data truncate`, `data update` and `data users`
- `auth list`, `auth who`, `env list` and `env who`
- `environment-variables export` without `--output`

These commands wrote their result as progress lines to stderr, and nothing to stdout. **Read it from stdout now:**

- `data schema`, `data export`, `data import` and `data copy`

`success` and `error` stay at the top. For example, `ppds data delete ... -f json | jq .deletedCount` becomes `jq .data.deletedCount`.

Also different on these commands:

- A field without a value is left out. Before, some were `null`.
- The JSON is on one line.
- `env who` reports an error as `error.code` and `error.message`. `error` was a text.
- When `data load` refuses a mapping file, or cannot match all columns, the columns and versions are in `data`, not in `error`. `refused` is gone: `error.code` says why.
- A run that is cancelled or fails before it starts also writes the envelope. Some wrote nothing to stdout.
- `data truncate` has an `error` whenever records remain, and `data.errors` says why each was refused.

### The result of `data import` and `data copy`

`data` has the counts for a success and for every failure after the first write, and `error.code` says how the run ended:

```json
{
  "version": "2.0",
  "success": false,
  "data": {
    "sourceRecordCount": 2,
    "recordsImported": 1,
    "recordsFailed": 1,
    "errors": [
      { "entity": "account", "recordId": "...", "phase": "Importing", "isUnconfirmed": false, "errorCode": "Data.RowRefused", "message": "Region is required" }
    ],
    "errorsOmitted": 0,
    "errorReport": { "errorsPath": "run-001.errors.jsonl", "progressPath": "run-001.progress.log", "summaryPath": "run-001.summary.json" }
  },
  "error": { "code": "Operation.PartialFailure", "message": "Not everything was written: 1 of 2 record(s) failed. First error: Region is required." }
}
```

This example leaves some counts out. `errors` lists at most 100 records, and `errorsOmitted` counts the rest. `data import --error-report` writes all of them to a file, and `errorReport` names it.

The progress lines on stderr stay, one JSON object on each line. `data copy` wrote two lines with `"phase": "complete"`, and the first said `"success": true` before anything was written. Now only the end of the copy has one.

### Error codes

Every error code has the form `Category.Name`. These are the ones that changed:

| Before | Now |
|---|---|
| `BASE_LANGUAGE_LABEL_ONLY` (a notice) | `MetadataAuthoring.BaseLanguageLabelOnly` |
| `CANNOT_DELETE_MANAGED` | `MetadataAuthoring.CannotDeleteManaged` |
| `CONFIRMATION_REQUIRED` | `Operation.ConfirmationRequired` |
| `DATAVERSE_ERROR` | `Data.RowRefused` |
| `DEPENDENCY_CONFLICT` | `MetadataAuthoring.DependencyConflict` |
| `DUPLICATE_OPTION_VALUE` | `MetadataAuthoring.DuplicateOptionValue` |
| `DUPLICATE_SCHEMA_NAME` | `MetadataAuthoring.DuplicateSchemaName` |
| `ENTITY_NOT_FOUND` | `MetadataAuthoring.EntityNotFound` |
| `INVALID_CONSTRAINT` | `Validation.InvalidValue` |
| `INVALID_INPUT` | `Validation.InvalidArguments` |
| `INVALID_KEY_ATTRIBUTE` | `MetadataAuthoring.InvalidKeyAttribute` |
| `INVALID_KEY_ATTRIBUTE_COUNT` | `MetadataAuthoring.InvalidKeyAttributeCount` |
| `INVALID_PREFIX` | `MetadataAuthoring.InvalidPrefix` |
| `INVALID_SCHEMA_NAME` | `MetadataAuthoring.InvalidSchemaName` |
| `KEY_LIMIT_EXCEEDED` | `MetadataAuthoring.KeyLimitExceeded` |
| `LIMIT_EXCEEDED` | `Data.LimitExceeded` |
| `LOOKUP_DUPLICATE` | `Data.LookupDuplicate` |
| `LOOKUP_NOT_RESOLVED` | `Data.LookupNotResolved` |
| `MAPPING_INCOMPLETE` | `Data.MappingIncomplete` |
| `MAPPING_VALIDATION_FAILED` | `Data.MappingInvalid` |
| `MISSING_REQUIRED_FIELD` | `Validation.RequiredField` |
| `NO_RECORDS` | `Data.NoRecords` |
| `OPTION_NOT_FOUND` | `MetadataAuthoring.OptionNotFound` |
| `PUBLISH_NOT_COMPLETED` | `MetadataAuthoring.PublishNotCompleted` |
| `RECORD_NOT_FOUND` | `Operation.NotFound` |
| `SCHEMA_VERSION_INCOMPATIBLE` | `Data.MappingVersionNotSupported` |
| `SDK_OPERATION_FAILED` | `MetadataAuthoring.SdkOperationFailed` |
| `UNCONFIRMED_WRITE` | `Data.WriteUnconfirmed` |
| `USE_RELATIONSHIP_FOR_LOOKUP` | `MetadataAuthoring.UseRelationshipForLookup` |
| `WRITE_NOT_CONFIRMED` | `MetadataAuthoring.WriteNotConfirmed` |
| A number from Dataverse in `data update` and `data delete`, such as `-2147220969` | `Data.RowRefused`, or `Data.WriteUnconfirmed` when `isUnconfirmed` is true |

The names in the error report of `data import`, such as `MISSING_USER`, and the codes of its warnings are not error codes. They stay as they are. `errorCode` in the file of `--error-report` is Dataverse's own number, as before.

## Web resources that are not stored as UTF-8

A script or page can be stored in Dataverse in an old Windows encoding. Version 1 read it as UTF-8 and replaced each special character with `�`, without a message. `webresources get`, `webresources pull` and the extension now refuse to read it and say why.

**A folder that you pulled with version 1 can already hold such damaged text.** Dataverse still has the original as long as nobody pushed the file. If you changed the file, `webresources push` refuses it. To repair it:

1. Search the files of the folder for `�`.
2. Put the right characters back. Take them from your source control, or look at the web resource in Power Apps: `ppds webresources url <name>` prints the link.
3. Save the file as UTF-8 and run `ppds webresources push <folder>`. Then publish it, or add `--publish`.

A script can also contain `�` on purpose. It is pushed as before if the text in Dataverse is valid UTF-8.

## Owners in an import with a user mapping

This is about records whose owner is not in the file of `--user-mapping`. You don't need to change the file.

| Command | Before | Now |
|---|---|---|
| `data import` | Every such record went to the user who ran the import, also when it already existed | A new record belongs to the user who runs the import. An existing record keeps its owner |
| `data copy` | The owner of the source was sent, and the record failed if the target had no such user | The same as `data import` |

Both commands now say how many records came with such an owner. To give existing records a new owner, map the old owner in the file, or set `defaultUserId`. With `useCurrentUserAsDefault="false"` the owner of the source is sent.

If you ran `data import --user-mapping` over existing records with PPDS 1.x, check who owns them. Other user columns can have changed too: read the [notice](../reference/releases/user-columns-import.md).

## Exit codes that match the error

In PPDS 1.x two commands could end with different exit codes for the same error, and many ended with 2 whatever had happened. In 2.0 the error code decides the exit code. [Exit codes and error codes](/docs/reference/exit-codes) lists all of them. A script that only tests for 0 needs no change, with one exception: `data schema` exited 0 when it left out a table, and exits 1 now.

| What happened | Before | Now |
|---|---|---|
| A write was sent and could not be confirmed: a change of a table, column or choice (`MetadataAuthoring.WriteNotConfirmed`, `MetadataAuthoring.PublishNotCompleted`), the publish after it, `solutions import`, `flows enable`, `flows disable`, a view, a plug-in step or image, `forms repair-bindings` | 1, 2 or 10 | 12 |
| Dataverse did not answer any other change that a command sent, such as `publish --all` or `plugins enable` (`Operation.WriteNotConfirmed`) | 2 or 4 | 12 |
| Dataverse did not answer an upload of `webresources push`, or the publish after it. The push goes on with the next file and names the ones without an answer | 1 or 2 | 12 |
| Dataverse did not answer a write of `plugins deploy` for one of the assemblies, also when something else in the file failed | 2, or the code of a Custom API that failed after it, such as 4 or 6 | 12 |
| `import-jobs wait` stopped waiting, so the import can still be running | 2 | 12 |
| Dataverse did not answer a change of a table, column or choice in time | 4 | 12 |
| `api request` sent a POST, PATCH, PUT or DELETE and Dataverse did not answer | 3 | 12 |
| `api request` could not sign in, or could not reach Dataverse | 3 | 5 or 4 |
| `data load`, `data update`, `data delete`, `data truncate`, `data import` or `data copy` was stopped by a lost sign-in or connection after it began to write, and Dataverse answered every write that was sent | 2 | 5 or 4 |
| `data copy`, `data import` or `data truncate` was broken off, not by you, after records may have been written | 2 | 12 |
| `data truncate` lost the sign-in or connection before it deleted anything | 2 | 5 or 4 |
| `data schema` lost the connection, got no answer or was cancelled while it read a table | 2, or 0 without the table | 4, or 2 when you cancelled it |
| `data schema` wrote the schema without a table that does not exist or that you may not read | 0 | 1 |
| `data copy` got a `--temp-dir` that does not exist | 3 | 6 |
| An `auth` or `env` command failed | 2 | The exit code of the error: 3, 4, 5, 6 or 10 |
| `data update` or `data delete` could not sign in, or could not reach Dataverse, before it wrote anything | 2 | 5 or 4 |
| `data export`, `data schema`, `data load` or `data copy` failed before it wrote anything | 2 | The exit code of the error |
| A profile or an environment does not exist | 2, 4 or 5 | 6 |
| The command line is not complete, for example without a required option | 1 | 3 |
| An environment name fits more than one environment, or an environment URL is not valid | 4 | 3 |
| `webresources push` or `webresources pull` found a folder of another environment | 4 | 3 |
| `webresources get` read a script that is not stored as UTF-8. It saved the script with damaged characters; now it refuses it | 0 | 3 |
| `webresources pull` found such a script. It names the script and pulls the others | 0 | 1 |
| A file you named does not exist: `solutions import`, `deployment-settings validate`, `model-driven-app set-sitemap-xml`, `webresources push` | 3 | 6 |
| A `metadata` command got a value or a set of options that it cannot use | 8 | 3 |
| A `metadata` command got a table or an option that does not exist | 8 | 6 |
| A `metadata` command got a name that is already taken | 8 | 10 |
| `forms find-tab` or `forms find-section` found nothing | 2 | 6 |
| A name is in use, other components depend on it, or a draft or record changed meanwhile | 2 | 10 |
| The component is managed, or a privilege is missing | 2 | 9 |
| The SQL or FetchXML cannot be read, or SQL is not one read-only SELECT | 2 | 3 |
| The SQL endpoint cannot be used, or a web resource came back without its content | 2 | 4 |
| `deployment-settings validate` found errors in the file | 2 | 8 |
| A JSON file is not valid JSON: `deployment-settings sync`, `plugin-traces list --filter` | 1 or 2 | 3 |
| `plugins download` found that the output file exists | 2 | 3 |
| `solutions export` got a path outside the folder it may write to | 8 | 3 |

`Operation.Internal` now means a defect in PPDS. These errors had that code before:

| What happened | Error code now |
|---|---|
| Dataverse refused the request | `External.DataverseRefused`, or `External.MissingPrivilege` when a privilege is missing |
| Dataverse could not be reached | `Connection.Failed` |
| A file could not be read or written | `Operation.FileAccessFailed` |
| A file is not valid XML or not a ZIP file | `Validation.SchemaInvalid` |
| A profile has no stored secret or password | `Auth.InvalidCredentials` |
| A registration file is not valid | `Validation.InvalidValue` |
| Another publish is running in the environment | `Operation.InProgress` |
| The components that depend on the one to delete could not all be read | `MetadataAuthoring.DependencyCheckIncomplete` |

With `--output-format json`, `api request` now writes its own errors as JSON, like every other command. The answer of Dataverse is still printed as it is: on stdout when the request worked, otherwise on stderr.

A `forms` command that fails for another reason than the form XML, such as a lost connection, has the code of that reason instead of `Forms.InvalidFormXml`.

## Linux download of the CLI

The `ppds` file for Linux on the GitHub release page needs glibc 2.27 or later. It needed 2.23 before. `ldd --version` prints the version of your system. On an older system, install the CLI as a [.NET tool](/docs/getting-started/installation) instead.

## .NET libraries

This is for programs that use the packages PPDS.Dataverse or PPDS.Migration. PPDS.Plugins has not changed. The packages PPDS.Auth and PPDS.Query [are not published any more](/docs/reference/libraries).

In PPDS 1.x most types were public only because the CLI used them. In 2.0 a type is public when a program needs it to use the library. The [library reference](/docs/reference/libraries) describes 2.0. If your program no longer compiles, look here.

PPDS.Migration 2.0 needs exactly the PPDS.Dataverse version of the same release. If your project names both packages, update both together.

| You used | Use instead |
|---|---|
| `BulkOperationExecutor`, `QueryExecutor`, `DataverseMetadataQueryService`, `ThrottleTracker` | `IBulkOperationExecutor`, `IQueryExecutor`, `IMetadataQueryService`, `IThrottleTracker` from the service provider, after `AddDataverseConnectionPool` |
| `TieredImporter`, `ParallelExporter`, `DataverseSchemaGenerator` | `IImporter`, `IExporter`, `ISchemaGenerator` from the service provider, after `AddDataverseMigration` |
| `CmtDataReader`, `CmtSchemaReader`, `CmtSchemaWriter`, `DependencyGraphBuilder`, `ExecutionPlanBuilder` | The interface with the same name and an `I` in front, from the service provider |
| The classes in `PPDS.Dataverse.Generated`, such as `SystemUser` | Your own classes, made with `pac modelbuilder build` |
| `TdsQueryExecutor` | `Microsoft.Data.SqlClient` and the SQL endpoint of the environment. PPDS.Dataverse no longer brings that package in |
| `PPDS.Dataverse.Metadata.Authoring` | The requests of the Dataverse SDK, such as `CreateEntityRequest` |
| `ConnectionStringSource`, `ConnectionStringBuilder`, `SecretResolver`, `EnvironmentResolver` | `DataverseConnection` with `AddDataverseConnectionPool`, or a [`ServiceClientSource`](/docs/guides/authentication#sign-in-from-c) |
| `ConsoleProgressReporter`, `JsonProgressReporter` | Your own `IProgressReporter` |
| `UserMappingReader`, `UserMappingGenerator` | Fill a `UserMappingCollection` yourself, or use `ppds data users` and `ppds data import` |

`ConnectionStringRedactor`, `AuthenticationErrorDetector`, `ICachedMetadataProvider`, `ListResult`, `CorrelationIdScope` and the classes for single steps of an import have no replacement.

## Secrets that start with `@`

`ppds auth create --password @secret.txt` used to read the password from that file. This was never documented. **Now `@secret.txt` itself is the password,** without a warning, because a real password can start with `@`. The same holds for `--clientSecret`, `--certificatePassword`, `--auth-value`, `--sas-key` and `--secure-config`.

To use a secret from a file, let the shell read it:

```bash
ppds auth create --username user@example.com --password "$(cat secret.txt)"
```

```powershell
ppds auth create --username user@example.com --password (Get-Content secret.txt)
```

In a build job, set the client secret in the variable `PPDS_SPN_SECRET` instead.
