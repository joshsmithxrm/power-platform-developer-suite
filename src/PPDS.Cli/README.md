# PPDS CLI

Unified command-line tool for Dataverse operations. Part of [PPDS](https://github.com/joshsmithxrm/power-platform-developer-suite).

## Installation

```bash
# Global install
dotnet tool install --global PPDS.Cli

# Verify
ppds --help
```

## Native downloads and runtime support

GitHub release executables bundle .NET 10 for Windows x64/Arm64, macOS x64/Arm64
and Linux x64. No separate runtime installation is needed. The NuGet tool keeps
net8.0/net9.0/net10.0 assets; use .NET 10, because
Microsoft's support for .NET 8 and 9 ended on November 10, 2026. Linux native executables require glibc 2.27 or later;
meeting that ABI floor does not establish vendor support for an old distro.
See [distribution support and validation](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/maintainers/RELEASE.md#distributed-native-runtime).

## Quick Start

```bash
# 1. Create an auth profile (opens browser for login)
ppds auth create --name dev

# 2. Select your environment
ppds env select --environment "My Environment"

# 3. Run commands (uses active profile automatically)
ppds data export --schema schema.xml --output data.zip
```

## Command Structure

Plugin extraction caches embedded .NET Framework references under the OS local application
data directory at `PPDS/cache/net462-ref/<resource-hash>`. Cache storage must be protected
against writes by other unprivileged OS accounts. Unsafe owners, write permissions, or
cache links produce a warning on stderr; use protected local user storage to restore
normal extraction. Custom macOS ACLs granting mutation are conservatively rejected.
Legacy `<temp>/ppds-<username>/net462-ref` directories are never read, migrated, or deleted
automatically. This boundary does not protect against processes running as the same
account or administrators/root.

```
ppds                       (default: shows help)
├── auth                   Authentication profile management
├── env                    Environment discovery and selection
├── data                   Data operations (export, import, copy, analyze, load, update, delete, truncate, schema, users)
├── plugins                Plugin registration management
├── plugin-traces          Browse and manage plugin trace logs
├── query                  Execute FetchXML and SQL queries
├── metadata               Browse entity and attribute metadata
├── solutions              Manage Power Platform solutions
├── import-jobs            Monitor solution import jobs
├── environment-variables  Manage environment variables
├── flows                  Manage cloud flows
├── connections            List Power Platform connections
├── connection-references  Manage connection references
├── deployment-settings    Generate and sync deployment settings
├── users                  Manage system users
├── roles                  Manage security roles
├── webresources           Manage web resources (pull, push, publish, create, update)
├── forms                  Inspect and change forms
├── views                  Manage views
├── model-driven-app       Manage model-driven app navigation and components
├── custom-apis            Manage custom APIs
├── service-endpoints      Manage service endpoints
├── data-providers         Manage data providers
├── data-sources           Manage data sources
├── schema                 Compare schemas across environments and data packages
├── api                    Send raw requests to the Dataverse Web API
├── publish                Publish customizations
├── logs                   Show recent log entries or bundle diagnostics for a bug report
├── docs                   Open the documentation in the browser
└── version                Show the version, and check for updates
```

> **Removed in 2.0:** the old names `plugintraces`, `environmentvariables`, `connectionreferences` and
> `importjobs`, and the groups `metadata table`, `metadata column` and `metadata choice`. The command says what
> to use instead, and the [upgrade guide](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/guides/upgrade-to-2.0) lists them all.

---

## Moving from the TUI

Running `ppds` now shows help. The interactive command has been removed. Existing authentication profiles and environment settings are preserved. Use the VS Code extension for a graphical workspace or explore the CLI commands below.

~~~sh
ppds auth list
ppds env --help
ppds query --help
~~~

## Authentication

The CLI uses stored authentication profiles. Create a profile once, then all commands use it automatically.

### Authentication Methods

| Method | Flags | Use Case |
|--------|-------|----------|
| Interactive Browser | (default) | Development - opens browser |
| Device Code | `--deviceCode` | Headless/SSH environments |
| Client Secret | `--applicationId` + `--clientSecret` + `--tenant` | CI/CD pipelines |
| Certificate File | `--applicationId` + `--certificateDiskPath` + `--tenant` | Automated jobs |
| Certificate Store | `--applicationId` + `--certificateThumbprint` + `--tenant` | Windows servers |
| Managed Identity | `--managedIdentity` | Azure-hosted workloads |
| GitHub OIDC | `--githubFederated` + `--applicationId` + `--tenant` | GitHub Actions |
| Azure DevOps OIDC | `--azureDevOpsFederated` + `--applicationId` + `--tenant` | Azure Pipelines |

### Examples

```bash
# Interactive auth (default - opens browser, or device code in headless environments)
ppds auth create --name dev

# Service principal for CI/CD
ppds auth create --name ci \
  --applicationId "00000000-0000-0000-0000-000000000000" \
  --clientSecret "$CLIENT_SECRET" \
  --tenant "00000000-0000-0000-0000-000000000000" \
  --environment "https://myorg.crm.dynamics.com"

# Certificate auth
ppds auth create --name prod \
  --applicationId "00000000-0000-0000-0000-000000000000" \
  --certificateDiskPath "/path/to/cert.pfx" \
  --certificatePassword "$CERT_PASSWORD" \
  --tenant "00000000-0000-0000-0000-000000000000"

# Managed Identity (Azure-hosted)
ppds auth create --name azure --managedIdentity

# GitHub Actions OIDC
ppds auth create --name github \
  --githubFederated \
  --applicationId "00000000-0000-0000-0000-000000000000" \
  --tenant "00000000-0000-0000-0000-000000000000"
```

---

## Commands Reference

### `ppds auth`

Manage authentication profiles stored on this computer.

| Command | Description |
|---------|-------------|
| `ppds auth create` | Create a new authentication profile |
| `ppds auth list` | List all profiles |
| `ppds auth select` | Set the active profile |
| `ppds auth delete` | Delete a profile |
| `ppds auth update` | Update profile settings |
| `ppds auth name` | Rename a profile |
| `ppds auth clear` | Delete all profiles, saved sign-in tokens and stored credentials |
| `ppds auth who` | Show details of the active profile, or of `--profile <name>` |

### `ppds env`

Discover and select Dataverse environments.

| Command | Description |
|---------|-------------|
| `ppds env list` | List available environments via Global Discovery |
| `ppds env select` | Select environment for the current profile |
| `ppds env who` | Verify connection and show environment info |
| `ppds env config` | Set an environment's label, type and colour |

```bash
# List environments accessible to current profile
ppds env list

# Select by exact display name, unique name or ID (any case; part of a name selects nothing)
ppds env select --environment "Dev"

# Select by URL
ppds env select --environment "https://myorg.crm.dynamics.com"

# Verify connection
ppds env who

# Label and colour an environment
ppds env config https://myorg.crm.dynamics.com --label "Contoso Dev" --color Green
```

The saved type decides whether writes to the environment need a confirmation: Production is protected. If you saved no type, PPDS asks the environment itself when a command is about to write. A sandbox, developer or trial environment then needs no confirmation. Production, the default environment, Dataverse for Teams, a type that PPDS does not know and an environment that does not answer are protected. A type that you saved always wins, also when a command names the environment by another of its addresses, such as `https://myorg.api.crm.dynamics.com`. So save `--type Production` for a sandbox that you want protected.

#### Confirming a protected environment

Every command that writes to Dataverse writes to a protected environment only when you confirm its address with `--confirm-env <url>`. Without it nothing is written and the command exits 11. This is checked before the command connects, with two exceptions that sign in first: an environment that you gave by name is looked up, and one without a saved type is asked for its type. A `--dry-run` needs no confirmation. `--force` answers other questions, not this one. At a terminal the command asks for the address instead, unless `CI`, `TF_BUILD` or `GITHUB_ACTIONS` is set or standard error goes to a file. The address of another environment is always refused.

`data copy` needs only its target confirmed. For `data update` and `data delete`, `--reviewed` with the code of a dry run confirms the environment too: the dry run shows the address and its protection next to the code, and the code is valid only there.

A build machine normally has no saved types, so a pipeline needs the option for production. It does no harm for other environments, so the same step can serve all of them:

```bash
ppds solutions import ./out/MySolution.zip --environment "$PPDS_ENVIRONMENT_URL" --confirm-env "$PPDS_ENVIRONMENT_URL"
```

If an environment that you do not want protected reports another type, such as the default environment, the job can save the type once instead. Later steps that use the same configuration folder then need no confirmation:

```bash
ppds env config "$PPDS_ENVIRONMENT_URL" --type Test --confirm-lower-protection "$PPDS_ENVIRONMENT_URL"
```

#### Lowering an environment's protection

A `--type` change that lowers that protection, for example Production to Development, is itself protected: an interactive run asks you to type the environment URL, and a non-interactive run needs `--confirm-lower-protection <url>`; without it nothing is saved and the command exits 11, as it does for every refusal of such a change (a wrong or mistyped address, or a cancel at the prompt). The same goes for `--remove` when the saved entry protects the environment, because the type that the environment reports decides from then on. The MCP server never lowers protection, and the VS Code extension asks in a modal. The acknowledgement stops a refused script or agent from lowering protection blindly; it does not stop a local process that deliberately passes it, on the CLI or over the daemon. The check before the prompt and the save are separate reads of `environments.json`; the save checks the entry it replaces, under a lock every PPDS process on the same machine takes (it does not hold on a network share that does not enforce it, across machines that sync the folder, or with `DOTNET_SYSTEM_IO_DISABLEFILELOCKING` set), so when another process changed the environment in between the stricter result wins.

### `ppds data`

Data migration operations.

| Command | Description |
|---------|-------------|
| `ppds data export` | Export data to a ZIP file |
| `ppds data import` | Import data from a ZIP file |
| `ppds data copy` | Export + import in one operation |
| `ppds data analyze` | Analyze schema (offline, no connection) |
| `ppds data schema` | Generate migration schema from metadata |
| `ppds data users` | Generate user mapping for cross-environment migrations |
| `ppds data load` | Load CSV data into an entity |
| `ppds data create` | Create one record in an entity |
| `ppds data update` | Update records in an entity |
| `ppds data delete` | Delete records from an entity |
| `ppds data truncate` | Delete ALL records from an entity |

#### Export

```bash
ppds data export --schema schema.xml --output data.zip
```

Options:
- `--schema` (required) - Path to schema.xml
- `--output`, `-o` (required) - Output ZIP file path
- `--profile`, `-p` - Profile name(s), comma-separated for pooling
- `--environment`, `-e` - Override environment URL
- `--parallel` - Max concurrent entity exports (default: CPU * 2)
- `--batch-size` - Records per API request (default: 5000)
- `--output-format`, `-f` - Output format (Text or Json)
- `--verbose`, `-v` - Verbose logging
- `--debug` - Diagnostic logging

#### Import

```bash
ppds data import --data data.zip --mode Upsert
```

Import and copy refuse the whole data, before anything is written, if the target would round a decimal, floating point or currency value in it. The message names the table, column and record. For a currency column whose places come from the record's currency (`transactioncurrencyid`), the fewest decimal places of any currency count if that currency is missing from the data or from the target, if the import sets it only after the amount, or if `--skip-unresolved-lookups` may leave it out. The message says which, and what to do.

Import and copy do not support elastic tables. If the schema has one, or a table that is missing in the environment, nothing is written and the message names it. Set `importMode="skip"` on the table to go on without it.

The data commands that write (`load`, `update`, `delete`, `truncate`, `import` and `copy`) stop at the first error unless you add `--continue-on-error`. They exit 0 when every record was written, 1 when records failed, 12 when Dataverse did not answer for a write, and 2 when the run was cancelled. When something other than a record stopped it, the [exit code is the one of the error](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/reference/exit-codes), such as 4 for a lost connection. An archive or schema that is refused before the first write exits 3. After a 12, verify unconfirmed writes in the target before retrying. A confirmed primary write alone does not establish that its later updates or relationships succeeded.

Options:
- `--data`, `-d` (required) - Path to data.zip
- `--mode` - Named modes are Create, Update and Upsert (default). Use `importMode="skip"` only on individual tables.
- `--profile`, `-p` - Profile name(s), comma-separated for pooling
- `--environment`, `-e` - Override environment URL
- `--user-mapping` - User mapping XML file. A new record whose owner is not in the file belongs to you, and an existing record keeps its owner. The import says how many records this affects
- `--strip-owner-fields` - Let Dataverse assign current user as owner
- `--skip-missing-columns` - Skip columns not in target environment
- `--skip-unresolved-lookups` leaves an unresolved optional lookup unset and reports it. By default an unresolved lookup fails its row. User mapping takes priority for immediate lookups. A confirmed write supplies the mapped ID. If this import tried to write the referenced row and could not confirm it, the lookup is unresolved. Otherwise the importer sends the source ID, including for rows outside the data, filtered rows, skipped tables and rows still being processed. A lookup to a row written later in the same import is set by a second update, under the same rules, once the row that carries it is confirmed. With stop-on-error, a row rejected for an immediate lookup stops the import before any row of its table is sent. A rejection for a deferred lookup stops it after the primary writes and before any deferred update. The importer counts and lists every withheld link. A skipped source table or filtered source row is an expected skip. An unconfirmed source write or unresolved target makes the import unsuccessful. For a role it did not try to write, the importer checks the target by role ID. These rules also apply to `data copy`. After correcting the data, rerun in Upsert mode to update those records by ID. If a write outcome cannot be matched to its records, their deferred updates are withheld and their deferred lookups are listed as warnings regardless of this option.
- `--bypass-plugins` - Bypass plugins: sync, async, or all
- `--bypass-flows` - Bypass Power Automate flows
- `--error-report` - Use a new report base for each run, such as `reports/run-001`. The CLI removes a final extension and adds `.errors.jsonl`, `.progress.log` and `.summary.json`. For example, `run.001` and `run.002` both select `run`. Keep reports separate from input data and mappings. Existing outputs are refused after validation. A stream write failure stops the run and prevents a new summary. If the final progress line fails, a summary may already exist. When the command reports incomplete output, check the target before retrying with a fresh report name. A partial error file may omit failed rows. In the summary, `recordsFailed` counts records that were not written, and `recordsIncomplete` counts records that were written but missed a lookup, file, state change or rule publication.
- The command waits for the report writer and service provider to finish their cleanup attempts before it sends the final import progress event. The summary file describes the import and can exist before cleanup finishes. Cleanup can fail after writes succeed. On cancellation during import, the CLI reports available counts. When restoration reports a failure, the CLI warns that plugin steps may still be disabled, in a progress event before the final event when the import completes. When a file upload failed and a later step fails, the final progress event says so without file details. Check their state before retrying even if no warning appears. Check the reported counts and the target before retrying, even if the command exits with an error. In JSON mode the command lists report destinations in an initial progress event on stderr. These paths do not guarantee that files were written. Progress events are JSON objects. The CLI header and diagnostic logs can also appear on stderr as plain text.
- `--continue-on-error` - Go on with the other records when a record fails (default: false). Without it, the import sends no further batch of any table after a rejected or unconfirmed row, and starts no further table. Requests already sent finish, so a table that was being written at the same time can be written in part. The import counts the rows it did not send and names the tables it did not write. Tables that were written completely still get their deferred lookups, files, state changes and links, unless the import reports that it skipped them
- `--output-format`, `-f` - Output format (Text or Json)
- `--verbose`, `-v` - Verbose logging
- `--debug` - Diagnostic logging

#### Copy

Export from source and import to target in one operation:

```bash
ppds data copy \
  --schema schema.xml \
  --source-env "Dev" \
  --target-env "QA"
```

#### Analyze

Analyze schema offline (no connection required):

```bash
ppds data analyze --schema schema.xml
```

#### Schema

Generate migration schema from Dataverse metadata.

```bash
ppds data schema --entities account,contact --output schema.xml
```

Options:
- `--entities` (required) - Entity logical names (comma-separated)
- `--output`, `-o` (required) - Output schema file path
- `--include-audit-fields` - Include createdon, createdby, etc.
- `--disable-plugins` - Emit the legacy `disableplugins=true` attribute. For PPDS import and copy, regenerate without this option or set the attribute to false on each active table. PPDS leaves shared plug-in registrations untouched.
- `--include-attributes` - Whitelist specific attributes
- `--exclude-attributes` - Blacklist specific attributes
- `--output-format`, `-f` - Output format (Text or Json)

Image and activity party columns (such as `to` and `cc` of an email) are left out with a warning, because an export cannot hold their values. Choices (multi-select) columns are included. On import, their list replaces the choices in the target, and a record without the column keeps the ones it has.

To keep demo data current, add `dateMode` to a date column in the schema file before you export. An import then moves the dates by the time since the export:

| `dateMode` | Moves by |
|---|---|
| none, or `absolute` | nothing |
| `relative` | whole weeks, to the nearest week, which keeps the weekday |
| `relativeDaily` | whole days, to the nearest day |
| `relativeExact` | the exact time (PPDS only) |

Importing the same file again later moves the dates again, to match the later time.

Dates move in UTC. If the clocks change between the old and the new date, a column that follows the user's time zone shows a time that is an hour off. If it holds midnight, as a user-local column that shows only the date does, it can show the day before. Date-only and time-zone-independent columns keep their day and time.

#### Users

Generate user mapping for cross-environment migrations.

```bash
ppds data users \
  --source-env "Dev" \
  --target-env "QA" \
  --output user-mapping.xml
```

Options:
- `--source-env`, `-se` (required) - Source environment
- `--target-env`, `-te` (required) - Target environment
- `--output`, `-o` (required) - Output mapping file path
- `--source-profile`, `-sp` - Profile for source (default: active)
- `--target-profile`, `-tp` - Profile for target (default: active)
- `--analyze` - Preview without generating file
- `--output-format`, `-f` - Output format (Text or Json)

A login may have changed hands. Check **both** the exit code and the generated file. The command includes disabled source users and considers only enabled target users. It prefers an exact Entra object ID. A unique domain match can still work when either ID is missing or all zeros.

An ambiguous match or conflicting known IDs returns exit code `1`. The file still contains the valid mappings unless you ran `--analyze`. The JSON fields `identityConflicts` and `ambiguousUsers` can include the same source. `notMappedCount` counts each source once. `defaultToImporterCount` counts the subset that defaults to the importing user under the generated settings. This count describes sources, even if the archive references only some of them.

With those settings, a new record that such a user owns belongs to the user who runs `data import` or `data copy`. A record that already exists keeps its owner. In other user columns `data import` sends no value, unless the same import wrote that user: an existing record keeps its own, in a new record the column is empty unless Dataverse fills it, and a new record fails if Dataverse requires the column. `data copy` sends the source user. Both commands say how many records came with such an owner, and `data import` also how many with such a user in another column. Without a configured mapping or fallback, immediate references to external users keep their source IDs, including owners. Both commands require a decision for conflicted references. The count excludes every identity conflict. For example, if four sources have no mapping and one has an identity conflict, three would default to the importing user. Resolve the conflict before importing affected records.

**Regenerate existing files and upgrade import and copy together.** Older files can contain an incorrect match. Older importers ignore conflict markers. For each affected source, keep its `identityConflict` entry and choose one of the following.

- Add a sibling `<mapping sourceId="…" targetId="…" />` using the source and intended target Dataverse system user IDs. Verify that the target account is enabled.
- To accept the importing user for that source, add `useCurrentUser="true"` to its `identityConflict` entry. Use a single target profile. This applies to that source only.

Keep all decisions directly under the root. Put `targetId` on `mapping` and `useCurrentUser` on `identityConflict`. Files containing conflicts accept only the documented elements and attributes. Import checks the signed-in user on the target when you acknowledge a conflict. If owner stripping or field metadata would prevent applying a chosen owner, resolve that conflict before importing.

For example, to assign one source to a verified target, keep both rows under `mappings` and substitute the actual system user IDs.

```xml
<identityConflict sourceId="11111111-1111-1111-1111-111111111111" />
<mapping sourceId="11111111-1111-1111-1111-111111111111" targetId="22222222-2222-2222-2222-222222222222" />
```

Import and copy stop before writes when the loaded data references an unresolved conflict. This check cannot recover missing recipients or settings from an incomplete archive. Shared defaults cannot resolve it. Review ordinary missing and ambiguous entries too, since a new record with such an owner belongs to the importing user. If you used an older file, verify ownership and user lookups on previously migrated records.

Use the reviewed mapping with import.
```bash
ppds data import --data data.zip --user-mapping user-mapping.xml
```

#### Load

Load CSV data into a Dataverse entity using bulk upsert.

```bash
ppds data load --entity account --file accounts.csv
```

Options:
- `--entity` (required) - Target entity logical name
- `--file` (required) - Path to CSV file
- `--key`, `-k` - Alternate key field(s) for upsert (comma-separated for composite)
- `--mapping`, `-m` - Path to column mapping JSON file
- `--generate-mapping` - Generate mapping template to file
- `--dry-run` - Validate without writing to Dataverse
- `--analyze` - Analyze mapping without loading data
- `--batch-size` - Records per batch (default: 100)
- `--bypass-plugins` - Bypass plugins: sync, async, or all
- `--bypass-flows` - Bypass Power Automate flows
- `--continue-on-error` - Go on with the other records when a record fails (default: false). When Dataverse refuses a record, the others of its batch are then sent again one at a time, so only the refused record fails. Without it, nothing of that batch is written and no further batch is sent; batches already sent finish
- `--skip-unmapped` - Leave out the columns of the file that match no column of the table
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--output-format`, `-f` - Output format (Text or Json)

##### Values in `data load`, `data create` and `data update`

Each value is converted by its column's type, read from the table's metadata, in the invariant culture; it is never guessed from its text. Anything that is not exact is refused before anything is written: `data load` checks the whole file first and writes no row if any problem is found, listing each by row and column (exit 3). A refusal names the row and the column header, not the cell's content; a refused control character is named by its code point and position.

The files that `data load` loads and `data update --file` updates must be UTF-8, with or without a byte order mark (Excel's "CSV UTF-8"), comma-separated, with RFC 4180 quoting: a field in double quotes may hold commas, line breaks and doubled quotes. A file that is not valid UTF-8 is refused: one saved as Excel's "CSV (Comma delimited)" (Windows-1252), a sequence cut off, and a UTF-16 or UTF-32 file. Nothing is trimmed. Every row must have the header's number of fields, and header names must not be empty or repeat (ignoring case). `data load --analyze` and `--generate-mapping` read only the header and a few sample values, with the earlier reader.

| Column type | Write |
|---|---|
| Whole number, big integer | `-12`: an optional sign and digits |
| Decimal, floating point, currency | `1234.5`: an optional sign, digits, a point and digits; no thousands separator, comma, exponent or currency symbol; at most 28 significant digits and no more decimal places than the column keeps |
| Currency whose decimal places come from the organization or from the record's currency (many currency columns) | the same, with at most the organization's pricing precision, or the precision of the currency given for the same record in `transactioncurrencyid`. If no currency is given, the fewest decimal places of any currency in the environment count. Giving `transactioncurrencyid` also sets the record's currency, so for an existing record give the one it already has; with `data update --filter`, all matching records get it. Dataverse would round a value with more, so it is refused |
| Text | the text exactly as given (`123` is text in a text column); no control characters other than tab and line breaks |
| Yes/no | `true`/`false`, `yes`/`no`, `y`/`n`, `1`/`0` |
| Choice, status, status reason | the option's integer value, or a label from the mapping file's `optionsetMap` |
| Lookup to one table, unique identifier | the record's GUID (`8-4-4-4-12`, optionally in braces; not all zeros) |
| Lookup to several tables (customer, owner, regarding) | in `--set`, the table, a colon and the record's GUID: `customerid=account:<GUID>`. In a file, the GUID, with the table in the mapping file's `lookup.entity`. Without a table it is refused |
| Lookup matched by a key field (`data load` mapping, `matchBy: field`) | the key field's text, compared ignoring case (`p-1` finds `P-1`); the key field must be a text column of the lookup's table, and the text must match exactly one record, also counting records whose key differs only in case (a GUID-shaped cell is text here) |
| Date and time (user local) | `2024-01-15T09:30:00Z` or `2024-01-15T09:30:00+01:00` |
| Date only | `2024-01-15` |
| Date and time (time-zone independent) | `2024-01-15T09:30:00Z`, stored as written |

A mapping file's `dateFormat` replaces the date forms for its column, read in the invariant culture. It must name a four-digit year (`yyyy`), a month and a day (such as `dd/MM/yyyy`), so that no part is taken from the machine; a two-digit year (`yy`), a fraction of a second and a one-letter format are refused. For a user-local column it must include a time zone (`K` or `zzz`).

A mapping file (`data load --mapping`, `data update --mapping`) is read strictly: its column names match the header ignoring case; two entries with the same name, or names equal ignoring case, are refused; property names are case-sensitive, and a name that is not one of the mapping's (such as `"Skip"`, `"Columns"` or a typo) or that is given twice is refused, as is a file without `columns` or of another major `version` (names that start with `_` are annotations and are allowed). `defaults` is not applied, so a file that gives any is refused: add the values to the CSV file as a column. A `dateFormat` on a column that is not a date and time, or an `optionsetMap` on a column that is not a choice, is refused. In `data update --mapping`, `skip` leaves a column out, `dateFormat` and `optionsetMap` work as in `data load`, and an entry that names no column of the file is refused. A `lookup` there takes the record's GUID only: `matchBy` other than `guid`, or an `entity` that the lookup cannot point to, is refused. The `entity` counts for the whole column, so put records that point to different tables in separate files.

In `data load`, a column that takes no value when a record is created and none when it is updated (such as `createdon`) is refused. A column that takes a value in only one of the two (such as `statecode` in many tables) is also refused, because a load may do either: skip it in the mapping file. The primary id column (for example `accountid`) is the record's id: the load updates the record with that id, or creates it with that id. It must not be empty or repeat, and it cannot be combined with `--key`. A key column that the mapping skips is not used: the load is refused unless another column gives that key. Auto-mapping refuses a header whose name matches two columns, by the table's prefix or once case, spaces, underscores and hyphens are ignored. An empty cell is not sent, except in an alternate key column (`--key`), where it refuses the whole load.

`--set` of `data create` and `data update` takes `field=value` pairs separated by commas. Write a value unquoted when it holds no comma and no double quote; otherwise wrap the whole value in double quotes and double each quote in it: `--set 'name="Smith, ""Jr""",rate=1.5'`. Unquoted `null` clears a column, and a column named twice is refused. In `data update --file`, the id column is the table's primary id column from metadata (for example `accountid`) unless `--id-column` names another, and an empty cell clears its column (sends null). `data update --id` takes a GUID written 8-4-4-4-12, optionally in braces, not all zeros (the same rule as `data delete`). A column that cannot be updated is refused, and in `data create` one that cannot be set when a record is created.

#### Create

Create one record. For many records, use `data load` with a CSV file.

```bash
# Create a record; its ID is written to stdout
ppds data create --entity account --set "name=Contoso,revenue=1500.50"

# A lookup that can point to several tables needs the table before the GUID
ppds data create --entity contact --set "lastname=Smith,parentcustomerid=account:00000000-0000-0000-0000-000000000001"

# Check the values and show the record, without creating it
ppds data create --entity account --set "name=Contoso" --dry-run

# Non-interactive (for CI/CD)
ppds data create --entity account --set "name=Contoso" --force
```

Options:
- `--entity` (required) - Target entity logical name
- `--set` (required) - Field values to set (field=value, comma-separated), as in `data update`
- `--force` - Skip the question (required for non-interactive). A protected environment still needs `--confirm-env`
- `--confirm-env` - Confirm a protected environment by its full URL
- `--dry-run` - Check the values and show the record, without creating it
- `--bypass-plugins` - Bypass plugins: sync, async, or all
- `--bypass-flows` - Bypass Power Automate flows
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--output-format`, `-f` - Output format (Text or Json). In JSON, the ID is `recordId`

Without `--force`, the command shows the record and asks you to type `create 1`. When Dataverse does not answer (exit code 12), the record may exist: look for it before you run the command again.

#### Update

Update records in a Dataverse entity. Unlike load (upsert), update fails if the record doesn't exist.

```bash
# Single record by GUID
ppds data update --entity account --id 00000000-0000-0000-0000-000000000001 --set "description=Updated"

# Single record by alternate key
ppds data update --entity account --key accountnumber=ACCT001 --set "description=Updated"

# Update multiple fields
ppds data update --entity account --id 00000000-0000-0000-0000-000000000001 --set "description=Updated,websiteurl=https://example.com"

# Set a customer or owner: the table, a colon and the GUID
ppds data update --entity account --id 00000000-0000-0000-0000-000000000001 --set "ownerid=team:00000000-0000-0000-0000-000000000002"

# Bulk update from CSV file (each row has ID + fields to update)
ppds data update --entity account --file updates.csv --id-column accountid

# Query-based update
ppds data update --entity account --filter "statecode = 0" --set "description=Active account"

# Dry-run (show the record count and the current and new values of a few records, without updating)
ppds data update --entity account --filter "statecode = 0" --set "description=Updated" --dry-run

# Non-interactive (for CI/CD)
ppds data update --entity account --filter "statecode = 0" --set "description=Updated" --force
```

Options:
- `--entity` (required) - Target entity logical name
- `--id` - Single record GUID to update
- `--key`, `-k` - Alternate key for lookup (field=value, comma-separated for composite)
- `--file` - Path to CSV file containing IDs and values to update
- `--id-column` - Column name for ID in CSV file (default: the table's primary id column from metadata)
- `--filter` - SQL-like filter expression to match records
- `--set` - Field values to set (field=value, comma-separated)
- `--mapping`, `-m` - Path to column mapping JSON file (for --file mode)
- `--force` - Skip the question about the records (required for non-interactive). A protected environment still needs `--confirm-env`
- `--confirm-env` - Confirm a protected environment by its full URL
- `--dry-run` - Preview records without updating
- `--max-affected` - Maximum records to update; if more match, nothing is updated
- `--batch-size` - Records per batch (default: 100)
- `--bypass-plugins` - Bypass plugins: sync, async, or all
- `--bypass-flows` - Bypass Power Automate flows
- `--continue-on-error` - Go on with the other records when a record fails (default: false). When Dataverse refuses a record, the others of its batch are then sent again one at a time, so only the refused record fails. Without it, nothing of that batch is written and no further batch is sent; batches already sent finish
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--output-format`, `-f` - Output format (Text or Json)

**Safety Features:**
- All updates require confirmation by default (type `update N` where N is the count)
- Use `--force` to skip that question in scripts/CI, and `--confirm-env <url>` for a protected environment
- Use `--dry-run` to preview what would be updated

#### Delete

Delete records from a Dataverse entity. Supports single-record delete, bulk delete from file, and query-based delete.

```bash
# Single record by GUID
ppds data delete --entity account --id 00000000-0000-0000-0000-000000000001

# Single record by alternate key
ppds data delete --entity account --key accountnumber=ACCT001

# Bulk from CSV file
ppds data delete --entity account --file ids.csv --id-column accountid

# Query-based delete
ppds data delete --entity account --filter "name like '%test%'"

# Dry-run (preview without deleting)
ppds data delete --entity account --filter "name like '%test%'" --dry-run

# Non-interactive (for CI/CD)
ppds data delete --entity account --filter "name like '%test%'" --force --max-affected 500
```

Options:
- `--entity` (required) - Target entity logical name
- `--id` - Single record GUID to delete
- `--key`, `-k` - Alternate key for lookup (field=value, comma-separated for composite)
- `--file` - Path to file containing record IDs (JSON array or CSV)
- `--id-column` - Column name for CSV file (default: entity primary key)
- `--filter` - SQL-like filter expression to match records
- `--force` - Skip the question about the records (required for non-interactive). A protected environment still needs `--confirm-env`
- `--confirm-env` - Confirm a protected environment by its full URL
- `--dry-run` - Preview records without deleting
- `--max-affected` - Maximum records to delete; if more match, nothing is deleted
- `--batch-size` - Records per batch (default: 100)
- `--bypass-plugins` - Bypass plugins: sync, async, or all
- `--bypass-flows` - Bypass Power Automate flows
- `--continue-on-error` - Go on with the other records when a record fails (default: false). Without it, a batch stops at its first failure and no further batch is sent; batches already sent finish, and the records left are listed as not attempted
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--output-format`, `-f` - Output format (Text or Json)

**Safety Features:**
- All deletes require confirmation by default (type `delete N` where N is the count)
- Use `--force` to skip that question in scripts/CI, and `--confirm-env <url>` for a protected environment
- Use `--dry-run` to preview what would be deleted
- Use `--max-affected` to delete nothing when more records match than you expect

#### Truncate

Delete ALL records from an entity. Designed for dev/test scenarios where you need to clear an entire table.

```bash
# Preview record count (dry-run)
ppds data truncate --entity account --dry-run

# Delete all records (interactive confirmation required)
ppds data truncate --entity account

# Non-interactive (for CI/CD scripts)
ppds data truncate --entity account --force

# With custom batch size
ppds data truncate --entity account --batch-size 500 --force
```

Options:
- `--entity` (required) - Target entity logical name
- `--dry-run` - Preview record count without deleting
- `--force` - Skip the question about the records (required for non-interactive). A protected environment still needs `--confirm-env`
- `--confirm-env` - Confirm a protected environment by its full URL
- `--batch-size` - Records per delete batch (default: 100, max: 1000)
- `--bypass-plugins` - Bypass plugins: sync, async, or all
- `--bypass-flows` - Bypass Power Automate flows
- `--continue-on-error` - Go on with the other records when a record fails (default: false). Without it, a batch stops at its first failure and no further records are read; batches already sent finish
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--output-format`, `-f` - Output format (Text or Json)

**Safety Features:**
- Requires typing `TRUNCATE <entity> <count>` to confirm (e.g., `TRUNCATE account 5000`)
- Use `--force` to skip that question in automation scripts, and `--confirm-env <url>` for a protected environment
- Use `--dry-run` to preview record count before deleting
- Progress reporting shows deletion rate and estimated time remaining

**When to use Truncate vs Delete:**
- Use `truncate` when you need to delete ALL records from an entity
- Use `delete --filter` when you need to delete a subset of records
- Truncate is optimized for bulk deletion with progress reporting

### `ppds query`

Execute FetchXML and SQL queries against Dataverse.

| Command | Description |
|---------|-------------|
| `ppds query fetch` | Execute a FetchXML query |
| `ppds query sql` | Run one read-only SQL SELECT, which Dataverse executes itself |

#### Fetch (FetchXML)

Execute FetchXML queries directly:

```bash
# From argument
ppds query fetch '<fetch top="10"><entity name="account"><attribute name="name"/></entity></fetch>'

# From file
ppds query fetch --file queries/active-accounts.xml

# From stdin
cat query.xml | ppds query fetch --stdin

# Export to CSV file
ppds query fetch --file query.xml -f csv --output results.csv
```

`--output` writes UTF-8 in every shell and does not replace a file that exists. With `>`, PowerShell can damage characters such as `ö` and `€`.

Dataverse sends at most 5,000 rows per request (500 for an elastic table). With `-f csv`, the command fails and writes no rows when there are more, unless you ask for one page (`--page`) or for no more rows than you get (`--top`).

Options:
- `--file` - Read FetchXML from file
- `--stdin` - Read FetchXML from stdin
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--top` - Limit number of results (at most 5,000 per request)
- `--page` - Page number (1-based)
- `--paging-cookie` - Paging cookie for continuation
- `--count` - Include total record count
- `--output-format`, `-f` - Output format (Text, Json, or Csv)
- `--output`, `-o` - Save the CSV to a new file. Needs `-f csv`

#### SQL

Run one read-only `SELECT`. Dataverse executes it itself, through its SQL (TDS) endpoint, and PPDS returns what Dataverse returned:

```bash
# Basic query, with a choice label
ppds query sql "SELECT name, revenue, statecodename FROM account WHERE statecode = 0"

# With limit and ordering
ppds query sql "SELECT name FROM account ORDER BY revenue DESC" --top 10

# Aggregates with GROUP BY
ppds query sql "SELECT statecode, COUNT(*) AS cnt FROM account GROUP BY statecode"

# JOIN queries
ppds query sql "SELECT a.name, c.fullname FROM account a INNER JOIN contact c ON a.primarycontactid = c.contactid"

# Export to CSV file
ppds query sql "SELECT name, revenue FROM account" -f csv --output accounts.csv

# Read further into a large result
ppds query sql "SELECT name FROM account ORDER BY name, accountid OFFSET 5000 ROWS FETCH NEXT 5000 ROWS ONLY"
```

With `-f csv`, the command fails and writes no rows when the default limit of 5,000 rows would cut the result. Raise the limit with `--top`.

Options:
- `--file` - Read SQL from file
- `--stdin` - Read SQL from stdin
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL
- `--top` - Limit number of results. The default is 5,000, unless the statement has its own `TOP` or `FETCH`
- `--count` - Include total record count, when the result is complete
- `--output-format`, `-f` - Output format (Text, Json, or Csv)

**What works:** joins, subqueries, `UNION`, `EXCEPT`, `GROUP BY`, window functions, `TOP`, and `OFFSET … FETCH`. Labels of choices and lookups are separate columns with `name` added, such as `statecodename`.

**What does not:** statements that write, `WITH`, and more than one statement. To change records, use [`ppds data`](#ppds-data). For FetchXML features such as `<condition operator="last-x-days">`, use `ppds query fetch`.

**The endpoint** must be switched on for the environment (**Enable TDS endpoint** in its product features), and your account needs the privilege **Allow user to access TDS endpoint**. FetchXML queries need neither.

### `ppds metadata`

Browse Dataverse entity and attribute metadata.

| Command | Description |
|---------|-------------|
| `ppds metadata entities` | List all entities |
| `ppds metadata entity <name>` | Get entity details |
| `ppds metadata attributes <entity>` | List attributes for an entity |
| `ppds metadata relationships <entity>` | List relationships for an entity |
| `ppds metadata keys <entity>` | List alternate keys for an entity |
| `ppds metadata optionsets` | List global option sets |
| `ppds metadata optionset <name>` | Get option set values |

#### Examples

```bash
# List all custom entities
ppds metadata entities --custom-only

# List entities matching a pattern (use * for contains)
ppds metadata entities --filter "*account*"

# Get details for a specific entity
ppds metadata entity account

# List lookup fields on an entity
ppds metadata attributes account --type Lookup

# View entity relationships
ppds metadata relationships account

# List alternate keys
ppds metadata keys account

# List global option sets
ppds metadata optionsets

# Get values for a specific option set
ppds metadata optionset statecode
```

Options:
- `--filter` - Filter by name pattern (supports `*` wildcard, e.g., `*account*`)
- `--custom-only` - Show only custom entities/attributes
- `--type` - Filter attributes by type (String, Lookup, DateTime, etc.)
- `--output-format`, `-f` - Output format (Text or Json)

### `ppds solutions`

Manage Power Platform solutions.

| Command | Description |
|---------|-------------|
| `ppds solutions list` | List solutions (supports `--include-managed`, `--filter`) |
| `ppds solutions get <name>` | Get solution details by unique name |
| `ppds solutions export <name>` | Export solution as ZIP file (supports `--managed`) |
| `ppds solutions import <file>` | Import solution ZIP file. A managed solution keeps unmanaged customizations in the target unless you add `--overwrite`; an unmanaged solution always replaces them. `--publish-workflows` asks for classic workflows to be activated; cloud flows do not depend on it. A [protected environment](#confirming-a-protected-environment) needs `--confirm-env <url>` |
| `ppds solutions components <name>` | List solution components (supports `--type`) |
| `ppds solutions publish` | Publish all customizations |
| `ppds solutions url <name>` | Get Maker portal URL for a solution |

### `ppds import-jobs`

Monitor solution import jobs.

| Command | Description |
|---------|-------------|
| `ppds import-jobs list` | List recent import jobs (supports `--solution`, `--top`). It shows how far an import came: `Completed`, or `Ended early` below 100 percent. `get` says whether it succeeded |
| `ppds import-jobs get <id>` | Get import job details, with the status from the import's own result |
| `ppds import-jobs data <id>` | Get raw XML data for an import job |
| `ppds import-jobs wait <id>` | Wait for import job to complete; exits 2 when the import failed |
| `ppds import-jobs url <id>` | Get Maker portal URL for an import job |

### `ppds environment-variables`

Manage environment variables.

| Command | Description |
|---------|-------------|
| `ppds environment-variables list` | List environment variables (supports `--solution`) |
| `ppds environment-variables get <name>` | Get environment variable details |
| `ppds environment-variables set <name> <value>` | Set environment variable value |
| `ppds environment-variables export` | Export for deployment settings (supports `--solution`, `--output`) |
| `ppds environment-variables url <name>` | Get Maker portal URL |

### `ppds flows`

Manage cloud flows.

| Command | Description |
|---------|-------------|
| `ppds flows list` | List cloud flows (supports `--solution`, `--state`) |
| `ppds flows get <name>` | Get flow details by unique name |
| `ppds flows url <name>` | Get Power Automate maker URL for a flow |
| `ppds flows enable --id <guid>` | Activate one solution-aware cloud-flow definition after preflight and verify its state |
| `ppds flows disable --all --solution <unique-name>` | Disable eligible definitions in one solution and report every outcome |

Exactly one of `--id`, `--name` (unique/schema name), or `--all` is required.
Batch operations require `--solution` and default to a maximum of 100 eligible
flows. `--max-flows` adjusts that explicit limit; an exceeded limit fails before
writing and never truncates the selection.

```bash
ppds connection-references analyze --solution MySolution
ppds flows enable --all --solution MySolution --dry-run --output-format Json
# After reviewing the plan and resolving any missing bindings:
ppds flows enable --all --solution MySolution --confirm-env https://org.crm.dynamics.com --expected-plan-hash <reviewed-hash>
```

Dry run reports a plan fingerprint and makes no writes. Execution resolves a fresh
plan; `--expected-plan-hash` rejects changed preconditions before writing. Bound
connection references do not prove credentials, permissions, licensing, DLP or
runtime connector health. This command does not bind connections or invoke flows.

Already matching states return `unchanged`. `--timeout` bounds state verification
per changed flow (default 60 seconds). A failed, cancelled or uncertain change
stops the remaining batch and returns a nonzero exit with complete per-flow
results. Inspect an `unknown` outcome before retrying. Disabling does not cancel
existing runs, and completed changes are not automatically rolled back.

### `ppds connections`

List Power Platform connections.

| Command | Description |
|---------|-------------|
| `ppds connections list` | List connections (supports `--connector`) |
| `ppds connections get <id>` | Get connection details by ID |

### `ppds connection-references`

Manage connection references with orphan detection.

| Command | Description |
|---------|-------------|
| `ppds connection-references list` | List connection references (supports `--solution`, `--orphaned`) |
| `ppds connection-references get <name>` | Get connection reference details |
| `ppds connection-references flows <name>` | List flows using a connection reference |
| `ppds connection-references connections <name>` | Show bound connection details |
| `ppds connection-references analyze` | Analyze flow-to-connection-reference relationships |

### `ppds deployment-settings`

Generate and sync deployment settings files.

| Command | Description |
|---------|-------------|
| `ppds deployment-settings generate` | Generate settings from current environment |
| `ppds deployment-settings sync` | Sync existing file with solution |
| `ppds deployment-settings validate` | Validate settings against solution |

### `ppds users`

Manage system users.

| Command | Description |
|---------|-------------|
| `ppds users list` | List users (supports `--filter`, `--include-disabled`, `--top`) |
| `ppds users show <user>` | Show user details (by GUID or domain name) |
| `ppds users roles <user>` | List roles assigned to a user |

### `ppds roles`

Manage security roles.

| Command | Description |
|---------|-------------|
| `ppds roles list` | List security roles (supports `--filter`) |
| `ppds roles show <role>` | Show role details and assigned users |
| `ppds roles assign <role> --user <user>` | Assign a role to a user |
| `ppds roles remove <role> --user <user>` | Remove a role from a user |

A role is given by id or by exact name. `assign` looks a name up among the roles of the user's business unit when the environment assigns a user only roles of their own business unit (record ownership across business units off, the default), refusing it when another business unit holds a different role of that name, and among the roles of every business unit when it is on; `remove` looks among the roles the user holds, and `show` among root roles. `--business-unit <name or id>` narrows a name to one business unit instead (a business unit name must itself match exactly one business unit; names are unique only under one parent, so use the id otherwise). A name that matches more than one role is refused, listing the matches, and nothing is changed: name the role by id, or add `--business-unit`.

### `ppds plugin-traces`

Browse and manage plugin trace logs for debugging plugin executions.

| Command | Description |
|---------|-------------|
| `ppds plugin-traces list` | List plugin traces with filtering |
| `ppds plugin-traces get <trace-id>` | Get full trace details |
| `ppds plugin-traces related [trace-id]` | Find related traces by correlation ID or record |
| `ppds plugin-traces timeline [trace-id]` | View hierarchical execution timeline |
| `ppds plugin-traces delete [trace-id]` | Delete plugin traces |
| `ppds plugin-traces settings get` | Get current plugin trace settings |
| `ppds plugin-traces settings set <value>` | Set plugin trace settings (Off, Exception, All) |

#### List

List plugin traces with optional filtering:

```bash
# List recent traces
ppds plugin-traces list

# Filter by plugin type
ppds plugin-traces list --type "MyPlugin.AccountPlugin"

# Filter by message
ppds plugin-traces list --message Create

# Filter by entity
ppds plugin-traces list --entity account

# Show only errors
ppds plugin-traces list --errors-only

# Quick time filters
ppds plugin-traces list --last-hour
ppds plugin-traces list --last-24h

# Filter by execution mode
ppds plugin-traces list --async-only       # Only async plugins
ppds plugin-traces list --mode Synchronous # Only sync plugins

# Show only nested traces (depth > 1)
ppds plugin-traces list --recursive

# Filter by record (entity name)
ppds plugin-traces list --record account

# Combine filters
ppds plugin-traces list --entity account --errors-only --last-24h --top 50
```

Options:
- `--type`, `-t` - Filter by plugin type name (contains)
- `--message` - Filter by message name (Create, Update, Delete, etc.)
- `--entity` - Filter by primary entity
- `--mode` - Filter by mode (Synchronous, Asynchronous)
- `--errors-only` - Show only traces with exceptions
- `--since` - Show traces created after this date/time
- `--until` - Show traces created before this date/time
- `--last-hour` - Show traces from the last hour
- `--last-24h` - Show traces from the last 24 hours
- `--async-only` - Show only asynchronous traces
- `--recursive` - Show only nested traces (depth > 1)
- `--record` - Filter by record (entity name)
- `--filter` - Path to filter file (JSON). Its properties are `typeName`, `messageName`, `primaryEntity`, `mode`, `operationType`, `minDepth`, `maxDepth`, `createdAfter`, `createdBefore`, `minDurationMs`, `maxDurationMs`, `hasException`, `correlationId`, `requestId`, `pluginStepId` and `orderBy`; any other is ignored, with a warning. `mode` takes the names that `--mode` takes, and `operationType` takes `Plugin`, `WorkflowActivity` or `Unknown`. The numbers Dataverse uses for them (`0` is synchronous) work too. An option on the command line wins over the file
- `--top` - Maximum results (default: 50)
- `--profile`, `-p` - Profile name
- `--environment`, `-e` - Override environment URL

#### Get

Get full details for a specific trace:

```bash
ppds plugin-traces get 00000000-0000-0000-0000-000000000001
```

Returns trace details including message block, exception details, configuration, and secure configuration.

#### Related

Find traces related by correlation ID (same transaction) or record:

```bash
# From a trace ID (looks up its correlation ID)
ppds plugin-traces related 00000000-0000-0000-0000-000000000001

# By correlation ID directly
ppds plugin-traces related --correlation-id 00000000-0000-0000-0000-000000000002

# By record (entity name)
ppds plugin-traces related --record account
```

Options:
- `--correlation-id` - Look up by correlation ID
- `--record` - Filter by record (entity name)
- `--top` - Maximum results (default: 1000)

#### Timeline

View hierarchical execution timeline for correlated traces:

```bash
# From a trace ID
ppds plugin-traces timeline 00000000-0000-0000-0000-000000000001

# By correlation ID
ppds plugin-traces timeline --correlation-id 00000000-0000-0000-0000-000000000002
```

Shows nested execution tree with depth indicators, timing, and status.

#### Delete

Delete plugin traces:

```bash
# Single trace
ppds plugin-traces delete 00000000-0000-0000-0000-000000000001

# Multiple traces by ID
ppds plugin-traces delete --ids id1,id2,id3

# Delete traces older than 7 days (shows the cut-off and the count, then asks)
ppds plugin-traces delete --older-than 7d

# Delete all traces (requires --force)
ppds plugin-traces delete --all --force

# Preview without deleting
ppds plugin-traces delete --older-than 24h --dry-run
```

Options:
- `--ids` - Comma-separated list of trace IDs
- `--older-than` - Delete traces created before now minus this age, with now read from this machine's clock in UTC (the cut-off is shown before anything is deleted, a forced run included). The age is a whole number from 1 followed by `d` (days), `h` (hours) or `m` (minutes), such as `7d`, `24h` or `30m`, at most 36500 days; anything else, `0` and negative values included, is refused. Without `--force` it asks to confirm the cut-off and the count, so JSON output or redirected input needs `--force` (or `--dry-run`)
- `--all` - Delete all traces
- `--dry-run` - Preview without deleting
- `--force` - Skip confirmation prompt
- `--correlation-id` - A tracing ID for this command. It does not choose which traces are deleted: with `--older-than` or `--all`, a warning says so

#### Settings

Manage plugin trace logging settings:

```bash
# Get current setting
ppds plugin-traces settings get

# Set trace level
ppds plugin-traces settings set Off        # Disable tracing
ppds plugin-traces settings set Exception  # Trace only exceptions
ppds plugin-traces settings set All        # Trace all executions
```

---

## High-Throughput Pooling

For large migrations, use multiple Application User profiles to multiply API quota:

```bash
# Create profiles for each Application User
ppds auth create --name app1 --applicationId $ID1 --clientSecret $SECRET1 --tenant $TENANT --environment "Prod"
ppds auth create --name app2 --applicationId $ID2 --clientSecret $SECRET2 --tenant $TENANT --environment "Prod"
ppds auth create --name app3 --applicationId $ID3 --clientSecret $SECRET3 --tenant $TENANT --environment "Prod"

# Use all three for 3x API quota
ppds data import --data large-dataset.zip --profile app1,app2,app3
```

Each Application User gets 6,000 requests per 5-minute window. Three users = 18,000 requests per 5-minute window.

---

## CI/CD Examples

### GitHub Actions

```yaml
- name: Install PPDS CLI
  run: dotnet tool install --global PPDS.Cli

- name: Create auth profile
  run: |
    ppds auth create --name ci \
      --applicationId "${{ vars.DATAVERSE_CLIENT_ID }}" \
      --clientSecret "${{ secrets.DATAVERSE_CLIENT_SECRET }}" \
      --tenant "${{ vars.DATAVERSE_TENANT_ID }}" \
      --environment "${{ vars.DATAVERSE_URL }}"

- name: Export data
  run: ppds data export --schema schema.xml --output data.zip

- name: Import data
  run: ppds data import --data data.zip --mode Upsert --confirm-env "${{ vars.DATAVERSE_URL }}"
```

### GitHub Actions with OIDC (No Secrets)

```yaml
- name: Create auth profile (OIDC)
  run: |
    ppds auth create --name ci \
      --githubFederated \
      --applicationId "${{ vars.DATAVERSE_CLIENT_ID }}" \
      --tenant "${{ vars.DATAVERSE_TENANT_ID }}" \
      --environment "${{ vars.DATAVERSE_URL }}"
```

---

## Global Options

These options are available on all commands:

| Option | Short | Description |
|--------|-------|-------------|
| `--output-format` | `-f` | Output format: `text` (default) or `json`. On `data load`, `-f` is `--file`, so use `-o` there. On commands where `-f` belongs to another option (`--force` on `query history clear`; `--file` on `deployment-settings sync`) use the long form `--output-format` |
| `--quiet` | `-q` | Show only warnings and errors. A [warning about your version](#updates-and-warnings-about-your-version) still shows |
| `--verbose` | `-v` | Show debug messages |
| `--debug` | | Show trace-level diagnostics |
| `--correlation-id` | | Correlation ID for distributed tracing. On `plugin-traces list`, `related` and `timeline` it is a filter instead |

### Short options

A short option means the same on every command: `-e` (or `-env`) is `--environment`, `-p` is `--profile`,
`-f` is `--output-format`, `-s` is `--solution` and `-v` is `--verbose`. Before 2.0 some stood for other options
on some commands. The [upgrade guide](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/guides/upgrade-to-2.0#short-options-with-one-meaning) lists them.

A mistyped option, or an empty `--environment` or `--profile`, stops the command with exit code 3 before it connects.
To pass a value that starts with a dash, put the options first, then `--` and the value:
`ppds environment-variables set new_x --environment <url> -- -abc`. Everything after `--` is a value, also an option.
Short options cannot be joined: write `-f json`, not `-fjson`.

---

## Exit Codes

The error code decides the exit code. [Exit codes and error codes](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/reference/exit-codes) lists the exit code of every error code, and the results that have an exit code without an error.

| Code | Name | Description |
|------|------|-------------|
| 0 | Success | It worked |
| 1 | PartialSuccess | Some of the work was done and some was not, or a comparison found differences. A data command that stopped at the first error also exits 1 |
| 2 | Failure | It failed, and no other code says more |
| 3 | InvalidArguments | An argument, or a file you named, cannot be used as it is. Nothing was changed in Dataverse |
| 4 | ConnectionError | Dataverse or another service was not reached, did not answer in time, or asked PPDS to slow down |
| 5 | AuthError | Not signed in, or the sign-in was refused |
| 6 | NotFoundError | Something you named does not exist: a profile, an environment, a file, a table, a record |
| 7 | MappingRequired | `data load` could not match every column; use `--generate-mapping` or `--skip-unmapped` |
| 8 | ValidationError | The input was read and did not pass a check: a mapping file, a filter that matches nothing, more records than `--max-affected` |
| 9 | Forbidden | Not allowed: a managed component or a missing privilege |
| 10 | PreconditionFailed | What is there now is in the way: dependents, a name in use, a draft or record that changed meanwhile |
| 11 | ConfirmationRequired | A confirmation is missing or names another environment, and nothing was changed. The error names the option to use: `--confirm-env <url>` for a protected environment, `--force` for a question that nobody can answer because stdin is redirected |
| 12 | Incomplete | The command ran and cannot say how it ended: a check that was not completed (`plugins diff`, the check after `plugins deploy`, the dependencies of a schema delete), or a write that was not confirmed (data, metadata, solution import, flows). Look at the environment before you run it again |

---

## Error Codes

Structured errors include a hierarchical code for programmatic handling:

| Category | Codes |
|----------|-------|
| `Auth.*` | ProfileNotFound, Expired, InvalidCredentials, InsufficientPermissions, NoActiveProfile, ProfileExists, CertificateError |
| `Connection.*` | Failed, Throttled, Timeout, EnvironmentNotFound, AmbiguousEnvironment, InvalidEnvironmentUrl |
| `Validation.*` | RequiredField, InvalidValue, FileNotFound, DirectoryNotFound, SchemaInvalid, InvalidArguments |
| `Operation.*` | NotFound, Duplicate, Dependency, PartialFailure, Cancelled, Internal, NotSupported |
| `Query.*` | ParseError, InvalidFetchXml, ExecutionFailed |

---

## JSON Output

The `--output-format json` option enables structured JSON output for tool integration:

```bash
ppds data export --schema schema.xml --output data.zip --output-format json
```

### Command Results

Every command that returns a result writes it in the same envelope, on stdout. `data` holds the result:

```json
{
  "version": "2.0",
  "success": true,
  "data": { ... },
  "timestamp": "2026-01-03T12:00:00Z"
}
```

Error response:
```json
{
  "version": "2.0",
  "success": false,
  "error": {
    "code": "Auth.ProfileNotFound",
    "message": "Profile 'production' not found.",
    "target": "production"
  },
  "timestamp": "2026-01-03T12:00:00Z"
}
```

Partial success (batch operations):
```json
{
  "version": "2.0",
  "success": true,
  "data": { ... },
  "results": [
    { "name": "account", "success": true },
    { "name": "contact", "success": false, "error": { "code": "Operation.NotFound", "message": "..." } }
  ],
  "timestamp": "2026-01-03T12:00:00Z"
}
```

A failed run can have both `error` and `data`, for example the counts of a `data import` that lost its connection, with the records that were refused in `data.errors`. A field without a value is left out. `version` goes up only when a field is removed or changes its type. In 2.0 the last commands that wrote their own JSON moved to the envelope: see the [upgrade guide](https://joshsmithxrm.github.io/power-platform-developer-suite/docs/guides/upgrade-to-2.0#json-output-in-one-format).

A command line that is refused before the command starts (exit code 3) writes only text to stderr. `api request` prints the response of Dataverse as it is, and `environment-variables export` with text output prints the content of a deployment settings file.

### Progress Output

Progress messages are written to **stderr** (not stdout), enabling piping:

```bash
# Progress goes to stderr, JSON data goes to stdout
ppds data analyze --schema schema.xml -f json 2>/dev/null | jq '.data.tiers'
```

Progress format (stderr, one JSON object per line):
```json
{"phase":"export","entity":"account","current":450,"total":1000,"rps":287.5}
```

### Updates and warnings about your version

At most once a day, and in the background, the CLI asks nuget.org whether there is a newer version and whether the version you have has a warning there: a deprecation or a known vulnerability. What it finds shows from the next command on, on stderr:

- **A newer version:** one line, `Update available: ...`. `--quiet` hides it.
- **A warning about your version:** several lines that start with `WARNING:`, or `SECURITY WARNING:` for a security problem. Every command shows it until you update, also with `--quiet` and without a network. Only `--help` and `--version` leave it out.

Both say how to update the way you installed the CLI. Nothing is blocked, and nothing is updated by itself. A command never waits for the check, so one that ends very quickly can end before it is done, and the next command asks again. `ppds version --check` asks at once and waits for the answer.

`ppds serve --quiet` is an exception: it neither asks nor shows anything. PPDS for VS Code starts `ppds serve` without it, so a warning is in the extension's output channel.

---

## Profile Storage

Profiles are stored locally:
- **Windows:** `%LOCALAPPDATA%\PPDS\profiles.json`
- **macOS/Linux:** `~/.ppds/profiles.json`

Secrets are encrypted using platform-native encryption (DPAPI on Windows).

Query history (`history/`), log files (`*.log`) and update-check state are kept in `~/.ppds` (`%USERPROFILE%\.ppds` on Windows).

Set `PPDS_CONFIG_DIR` to a folder to keep profiles, query history, logs and update-check state there instead, for example to isolate a second configuration or a test run. The self-update lock (`update.lock`) always stays in `~/.ppds`, since every configuration shares the one installed tool.

The folder does not isolate what the operating system keeps for your user account: saved client secrets and passwords, and the sign-in tokens in the macOS Keychain or a Linux keyring. `ppds auth clear` removes them for every configuration, also when it runs with an empty `PPDS_CONFIG_DIR`.

---

## Related

- [PPDS.Auth](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/src/PPDS.Auth) - Authentication library used by the CLI
- [PPDS.Migration](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/src/PPDS.Migration) - Migration engine library
- [PPDS.Dataverse](https://github.com/joshsmithxrm/power-platform-developer-suite/tree/main/src/PPDS.Dataverse) - Connection pooling and bulk operations
