# `ppds environment-variables` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.1. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.1**. On another version, the command's own `--help` decides.

## `ppds environment-variables`

```text
Description:
  Manage environment variables

Usage:
  ppds environment-variables [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  list                      List environment variables
  get <schemaName>          Get environment variable details
  set <schemaName> <value>  Set an environment variable value
  export                    Export environment variables for deployment settings
  url <schemaName>          Get the Maker portal URL for an environment variable
```

## `ppds environment-variables export`

```text
Description:
  Export environment variables for deployment settings

Usage:
  ppds environment-variables export [options]

Options:
  -s, --solution <solution>              Filter by solution unique name
  -o, --output <output>                  Output file path (default: stdout)
  -p, --profile <profile>                Authentication profile to use
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds environment-variables get`

```text
Description:
  Get environment variable details

Usage:
  ppds environment-variables get <schemaName> [options]

Arguments:
  <schemaName>  The schema name of the environment variable

Options:
  -p, --profile <profile>                Authentication profile to use
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds environment-variables list`

```text
Description:
  List environment variables

Usage:
  ppds environment-variables list [options]

Options:
  -s, --solution <solution>              Filter by solution unique name
  -p, --profile <profile>                Authentication profile to use
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds environment-variables set`

```text
Description:
  Set an environment variable value

Usage:
  ppds environment-variables set <schemaName> <value> [options]

Arguments:
  <schemaName>  The schema name of the environment variable
  <value>       The value to set

Options:
  -p, --profile <profile>                Authentication profile to use
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds environment-variables url`

```text
Description:
  Get the Maker portal URL for an environment variable

Usage:
  ppds environment-variables url <schemaName> [options]

Arguments:
  <schemaName>  The schema name of the environment variable

Options:
  -p, --profile <profile>                Authentication profile to use
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

