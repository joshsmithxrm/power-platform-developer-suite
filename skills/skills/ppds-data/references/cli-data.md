# `ppds data` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.3. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.3**. On another version, the command's own `--help` decides.

## `ppds data`

```text
Description:
  Data operations: export, import, copy, analyze, schema, users, load, update, delete, truncate

Usage:
  ppds data [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  export    Export data from Dataverse to a ZIP file
  import    Import data from a ZIP file into Dataverse
  copy      Copy data from source to target Dataverse environment
  analyze   Analyze schema and display dependency graph
  schema    Generate a migration schema from Dataverse metadata
  users     Generate user mapping file from source to target environment
  load      Load CSV data into a Dataverse entity
  update    Update records in a Dataverse entity (fails if record doesn't exist)
  delete    Delete records from a Dataverse entity
  truncate  Delete ALL records from an entity (DANGEROUS - use with caution)
```

## `ppds data analyze`

```text
Description:
  Analyze schema and display dependency graph

Usage:
  ppds data analyze [options]

Options:
  --schema <schema>                [Required] Path to schema.xml file
  -f, --output-format <Text|Json>  Output format [default: Text]
  -v, --verbose                    Enable verbose logging output
  --debug                          Enable diagnostic logging output
  -?, -h, --help                   Show help and usage information
```

## `ppds data copy`

```text
Description:
  Copy data from source to target Dataverse environment

Usage:
  ppds data copy [options]

Options:
  --schema <schema>                       [Required] Path to schema.xml file
  -sp, --source-profile <source-profile>  Authentication profile for source environment (defaults to active profile)
  -tp, --target-profile <target-profile>  Authentication profile(s) for target environment - comma-separated for parallel imports (defaults to active profile)
  -se, --source-env <source-env>          [Required] Source environment - accepts URL, friendly name, unique name, or ID
  -te, --target-env <target-env>          [Required] Target environment - accepts URL, friendly name, unique name, or ID
  --confirm-env <confirm-env>             Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  --temp-dir <temp-dir>                   Temporary directory for intermediate data file (default: system temp)
  --parallel <parallel>                   Maximum concurrent entity exports (only applies when schema contains multiple entities) [default: 16]
  --batch-size <batch-size>               Records per API request (all records are exported; this controls request size) [default: 5000]
  --bypass-plugins <all|async|sync>       Bypass custom plugin execution on target: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)
  --bypass-flows                          Bypass Power Automate flow triggers on target (no special privilege required)
  --skip-missing-columns                  Skip columns that exist in source but not in target environment (prevents schema mismatch errors)
  --continue-on-error                     Go on with the other records when a record fails. By default the command stops at the first error: no further rows are sent to any table, and requests already sent finish
  --strip-owner-fields                    Strip ownership fields (ownerid, createdby, modifiedby) allowing Dataverse to assign current user
  --skip-unresolved-lookups               Omit unresolved optional lookups and report each omission. Required lookups still fail. Immediate lookups use user mappings first, then confirmed writes. An attempted but unconfirmed write leaves the lookup unresolved. Other lookups are sent with their source ID, including to records outside the data, and Dataverse accepts or rejects them.
  --user-mapping <user-mapping>           Path to user mapping XML file for remapping user references. An owner who is not in the file: a new record belongs to the user who runs the copy, and an existing record keeps its owner. The copy says how many records this affects. useCurrentUserAsDefault="false" in the file sends such owners unchanged. Any other user who is not in the file is sent unchanged
  -f, --output-format <Text|Json>         Output format [default: Text]
  -v, --verbose                           Enable verbose logging output
  --debug                                 Enable diagnostic logging output
  -?, -h, --help                          Show help and usage information
```

## `ppds data delete`

```text
Description:
  Delete records from a Dataverse entity

Usage:
  ppds data delete [options]

Options:
  --entity <entity>                      [Required] Target entity logical name
  --id <id>                              Record ID to delete: an id is 36 characters, hexadecimal digits with hyphens as 8-4-4-4-12 (either letter case), optionally in one pair of braces; not all zeros, no spaces
  -k, --key <key>                        Alternate key field(s) for lookup. Format: field=value or field1=value1,field2=value2 for composite keys.
  --file <file>                          Path to file containing record IDs (JSON array or CSV with a header row); each id must be exact: an id is 36 characters, hexadecimal digits with hyphens as 8-4-4-4-12 (either letter case), optionally in one pair of braces; not all zeros, no spaces
  --id-column <id-column>                Column (CSV header or JSON property) holding the record IDs in the file (default: the table's primary id column)
  --filter <filter>                      SQL condition selecting the records to delete (e.g., "name like '%test%' AND statecode = 1"): a column compared with a literal, IN, LIKE, IS NULL or BETWEEN, joined by AND and OR; a choice or status column by its number, a yes/no column by 0 or 1; anything else is refused before any record is read
  --force                                Skip confirmation prompt (required for non-interactive execution). With --filter, the records are selected again when this runs. Nothing is compared with an earlier --dry-run: for that, use --reviewed instead.
  --dry-run                              Show the number of records, their names (of up to 10 records; of every record with -f json) and a review code for --reviewed, without deleting
  --reviewed <reviewed>                  The review code that --dry-run gave: deletes without a prompt, but only if it is the change of that preview and none of its records was written or deleted since; otherwise nothing is deleted, and the changed records are named when it can be told which they are. A change in a related table is not noticed: if the records were selected by one, run that query again first. This includes values that Dataverse keeps in another table, such as the address of an account. Nor is a record written in the moment between this check and the delete. --bypass-plugins and --bypass-flows are not part of the code. The code confirms the environment too, so --confirm-env is not needed
  --max-affected <max-affected>          Maximum number of records to delete: if more match, nothing is deleted
  --batch-size <batch-size>              Records per batch (default: 100) [default: 100]
  --bypass-plugins <all|async|sync>      Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)
  --bypass-flows                         Bypass Power Automate flow triggers
  --continue-on-error                    Go on with the other records when a record fails. By default the command stops at the first error
  -p, --profile <profile>                Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota.
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds data export`

```text
Description:
  Export data from Dataverse to a ZIP file

Usage:
  ppds data export [options]

Options:
  --schema <schema>                                    [Required] Path to schema.xml file
  -o, --output <output>                                [Required] Output ZIP file path
  -p, --profile <profile>                              Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota.
  -e, -env, --environment <environment>                Override the environment URL. Takes precedence over profile's bound environment.
  --parallel <parallel>                                Maximum concurrent entity exports (only applies when schema contains multiple entities) [default: 16]
  --batch-size <batch-size>                            Records per API request (all records are exported; this controls request size) [default: 5000]
  --page-parallel <page-parallel>                      Partitions per entity for page-level parallelism (0=auto, 1=disabled) [default: 0]
  --max-records-per-entity <max-records-per-entity>    Fail before writing if any entity exceeds this positive primary-row cap; requires paging cookies and skips count/partition reads. Schemas with relationships or image, binary or file columns, and filters other than plain filter/condition/value XML, are refused before export starts (default: unlimited)
  --page-parallel-threshold <page-parallel-threshold>  Minimum records before page-level parallelism activates [default: 5000]
  -f, --output-format <Text|Json>                      Output format [default: Text]
  --format <Cmt|Json>                                  Data export format: cmt (CMT-compatible XML ZIP) or json (PPDS-native JSON) [default: Cmt]
  -v, --verbose                                        Enable verbose logging output
  --debug                                              Enable diagnostic logging output
  -?, -h, --help                                       Show help and usage information
```

## `ppds data import`

```text
Description:
  Import data from a ZIP file into Dataverse

Usage:
  ppds data import [options]

Options:
  -d, --data <data>                      [Required] Path to data.zip file
  -p, --profile <profile>                Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota.
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  --bypass-plugins <all|async|sync>      Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)
  --bypass-flows                         Bypass Power Automate flow triggers (no special privilege required)
  --continue-on-error                    Go on with the other records when a record fails. By default the command stops at the first error: no further rows are sent to any table, and requests already sent finish
  --mode <Create|Update|Upsert>          Import mode: Create, Update, or Upsert. A table's own mode in the archive wins; a table marked skip is never written [default: Upsert]
  --user-mapping <user-mapping>          Path to user mapping XML file for remapping user references. An owner who is not in the file: a new record belongs to the user who runs the import, and an existing record keeps its owner. Any other user who is not in the file is replaced by the user who runs the import. The import says how many records this affects. useCurrentUserAsDefault="false" in the file sends such users unchanged
  --strip-owner-fields                   Strip ownership fields (ownerid, createdby, modifiedby) allowing Dataverse to assign current user
  --skip-missing-columns                 Skip columns that exist in exported data but not in target environment (prevents schema mismatch errors)
  --skip-unresolved-lookups              Omit unresolved optional lookups and report each omission. Required lookups still fail. Immediate lookups use user mappings first, then confirmed writes. An attempted but unconfirmed write leaves the lookup unresolved. Other lookups are sent with their source ID, including to records outside the data, and Dataverse accepts or rejects them.
  --impersonate-owners                   Preserve record ownership via CallerAADObjectId impersonation (requires --user-mapping)
  -f, --output-format <Text|Json>        Output format [default: Text]
  -v, --verbose                          Enable verbose logging output
  --debug                                Enable diagnostic logging output
  --error-report <error-report>          Use a new base path per import. The last extension is removed. After validation, errors stream to .errors.jsonl and progress to .progress.log. Completion writes .summary.json. Existing files are never overwritten.
  -?, -h, --help                         Show help and usage information
```

## `ppds data load`

```text
Description:
  Load CSV data into a Dataverse entity

Usage:
  ppds data load [options]

Options:
  --entity <entity>                      [Required] Target entity logical name
  --file <file>                          [Required] Path to the CSV file: UTF-8, with or without a byte order mark; comma-separated, RFC 4180 quoting
  -k, --key <key>                        Alternate key field(s) for upsert. Comma-separated for composite keys.
  -m, --mapping <mapping>                Path to column mapping JSON file. Names are case-sensitive; repeated or unknown entries are refused. A lookup with matchBy 'field' compares the key field's text ignoring case
  --generate-mapping <generate-mapping>  Generate mapping template to specified file
  --dry-run                              Validate without writing to Dataverse
  --batch-size <batch-size>              Records per batch (default: 100) [default: 100]
  --bypass-plugins <all|async|sync>      Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)
  --bypass-flows                         Bypass Power Automate flow triggers
  --continue-on-error                    Go on with the other records when a record fails. By default the command stops at the first error
  --skip-unmapped                        Load the file even if some columns match no column of the table, and leave those columns out
  --analyze                              Analyze mapping without loading data (preview which columns match)
  -p, --profile <profile>                Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota.
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -f, --output-format <Text|Json>        Output format [default: Text]
  -v, --verbose                          Enable verbose logging output
  --debug                                Enable diagnostic logging output
  -?, -h, --help                         Show help and usage information
```

## `ppds data schema`

```text
Description:
  Generate a migration schema from Dataverse metadata

Usage:
  ppds data schema [options]

Options:
  --entities <entities>                      [Required] Entity logical names to include (comma-separated, or give --entities several times)
  -o, --output <output>                      [Required] Output schema file path
  -p, --profile <profile>                    Authentication profile (defaults to active profile)
  -e, -env, --environment <environment>      Override the environment URL. Takes precedence over profile's bound environment.
  --include-audit-fields                     Include audit fields (createdon, createdby, modifiedon, modifiedby, overriddencreatedon)
  --disable-plugins                          Emit legacy disableplugins=true for other tools. PPDS refuses active tables with this setting.
  --include-attributes <include-attributes>  Only include these attributes (whitelist, comma-separated or multiple flags)
  --exclude-attributes <exclude-attributes>  Exclude these attributes (blacklist, comma-separated)
  --filter <filter>                          SQL-like filter per entity. Format: entity:expression (e.g., "account:statecode = 0"). Repeatable.
  -f, --output-format <Text|Json>            Output format [default: Text]
  -v, --verbose                              Enable verbose logging output
  --debug                                    Enable diagnostic logging output
  -?, -h, --help                             Show help and usage information
```

## `ppds data truncate`

```text
Description:
  Delete ALL records from an entity (DANGEROUS - use with caution)

Usage:
  ppds data truncate [options]

Options:
  --entity <entity>                      [Required] Entity logical name to truncate (delete ALL records)
  --dry-run                              Preview record count without deleting
  --force                                Skip confirmation prompt (required for non-interactive execution)
  --batch-size <batch-size>              Records per delete batch (default: 1000) [default: 1000]
  --bypass-plugins <all|async|sync>      Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)
  --bypass-flows                         Bypass Power Automate flow triggers
  --continue-on-error                    Go on with the other records when a record fails. By default the command stops at the first error
  -p, --profile <profile>                Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota.
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds data update`

```text
Description:
  Update records in a Dataverse entity (fails if record doesn't exist)

Usage:
  ppds data update [options]

Options:
  --entity <entity>                      [Required] Target entity logical name
  --id <id>                              Record ID to update: an id is 36 characters, hexadecimal digits with hyphens as 8-4-4-4-12 (either letter case), optionally in one pair of braces; not all zeros, no spaces
  -k, --key <key>                        Alternate key field(s) for lookup. Format: field=value or field1=value1,field2=value2 for composite keys.
  --file <file>                          Path to a CSV file of records to update, UTF-8 with or without a byte order mark: a header row, the table's primary id column (or --id-column) and the columns to update; RFC 4180 quoting. An empty cell clears its column. A file that is not UTF-8, a malformed row, a bad or repeated id or a value not in its column's form refuses the whole file before anything is written
  --id-column <id-column>                Column name containing record IDs in CSV file (default: entity primary key)
  --filter <filter>                      SQL condition selecting the records to update (e.g., "statecode = 0 AND name like 'Contoso%'"): a column compared with a literal, IN, LIKE, IS NULL or BETWEEN, joined by AND and OR; a choice or status column by its number, a yes/no column by 0 or 1; anything else is refused before any record is read
  --set <set>                            Field values to set: field=value pairs separated by commas. A value with no comma and no double quote is written as is; otherwise wrap the whole value in double quotes and double each quote in it (name="Smith, ""Jr"""). Unquoted null clears the column. Each value must be in its column's form (numbers as 1234.5, dates as 2024-01-15T09:30:00Z); anything else is refused before any record is read. Required for --id, --key, or --filter modes.
  -m, --mapping <mapping>                Path to column mapping JSON file (for --file mode): each entry renames a header (field), leaves it out (skip), or gives its dateFormat or optionsetMap; a lookup takes the record's GUID only; names are case-sensitive, and repeated or unknown entries, or an entry for a header the file does not have, are refused
  --force                                Skip confirmation prompt (required for non-interactive execution). With --filter, the records are selected again when this runs. Nothing is compared with an earlier --dry-run: for that, use --reviewed instead.
  --dry-run                              Show the number of records, the current and new values (of up to 10 records; of every record with -f json) and a review code for --reviewed, without updating
  --reviewed <reviewed>                  The review code that --dry-run gave: updates without a prompt, but only if it is the change of that preview and none of its records was written or deleted since; otherwise nothing is updated, and the changed records are named when it can be told which they are. A change in a related table is not noticed: if the records were selected by one, run that query again first. Nor is a record written in the moment between this check and the update. --bypass-plugins and --bypass-flows are not part of the code. The code confirms the environment too, so --confirm-env is not needed
  --max-affected <max-affected>          Maximum number of records to update: if more match, nothing is updated
  --batch-size <batch-size>              Records per batch (default: 100) [default: 100]
  --bypass-plugins <all|async|sync>      Bypass custom plugin execution: sync, async, or all (requires prvBypassCustomBusinessLogic privilege)
  --bypass-flows                         Bypass Power Automate flow triggers
  --continue-on-error                    Go on with the other records when a record fails. By default the command stops at the first error
  -p, --profile <profile>                Profile name(s). For high-throughput pooling, specify multiple Application User profiles comma-separated (e.g., app1,app2,app3) - each profile multiplies API quota.
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds data users`

```text
Description:
  Generate user mapping file from source to target environment

Usage:
  ppds data users [options]

Options:
  -sp, --source-profile <source-profile>  Authentication profile for source environment (defaults to active profile)
  -tp, --target-profile <target-profile>  Authentication profile for target environment (defaults to active profile)
  -se, --source-env <source-env>          [Required] Source environment - accepts URL, friendly name, unique name, or ID
  -te, --target-env <target-env>          [Required] Target environment - accepts URL, friendly name, unique name, or ID
  -o, --output <output>                   [Required] Output user mapping XML file path
  --analyze                               Analyze user differences without generating mapping file
  -f, --output-format <Text|Json>         Output format [default: Text]
  -v, --verbose                           Enable verbose logging output
  --debug                                 Enable diagnostic logging output
  -?, -h, --help                          Show help and usage information
```

