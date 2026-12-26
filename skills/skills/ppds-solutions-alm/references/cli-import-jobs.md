# `ppds import-jobs` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.3. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.3**. On another version, the command's own `--help` decides.

## `ppds import-jobs`

```text
Description:
  Monitor solution import jobs: list, get, data, wait

Usage:
  ppds import-jobs [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  list       List import jobs in the environment. An import that ended below 100 percent is listed as failed; 'get' and 'wait' read the import's own result
  get <id>   Get details for a specific import job
  data <id>  Get the raw XML data for an import job
  wait <id>  Wait for an import job to complete, and fail when the import failed
  url <id>   Get the Maker portal URL for an import job
```

## `ppds import-jobs data`

```text
Description:
  Get the raw XML data for an import job

Usage:
  ppds import-jobs data <id> [options]

Arguments:
  <id>  The import job ID

Options:
  -o, --output <output>                  Output file path (default: stdout)
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds import-jobs get`

```text
Description:
  Get details for a specific import job

Usage:
  ppds import-jobs get <id> [options]

Arguments:
  <id>  The import job ID

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds import-jobs list`

```text
Description:
  List import jobs in the environment. An import that ended below 100 percent is listed as failed; 'get' and 'wait' read the import's own result

Usage:
  ppds import-jobs list [options]

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>              Filter by solution name
  --top <top>                            Maximum number of results to return [default: 50]
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds import-jobs url`

```text
Description:
  Get the Maker portal URL for an import job

Usage:
  ppds import-jobs url <id> [options]

Arguments:
  <id>  The import job ID

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds import-jobs wait`

```text
Description:
  Wait for an import job to complete, and fail when the import failed

Usage:
  ppds import-jobs wait <id> [options]

Arguments:
  <id>  The import job ID

Options:
  --timeout <timeout>                    Maximum wait time in minutes [default: 30]
  --interval <interval>                  Poll interval in seconds [default: 5]
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

