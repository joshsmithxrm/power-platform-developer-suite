# `ppds connection-references` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.1. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.1**. On another version, the command's own `--help` decides.

## `ppds connection-references`

```text
Description:
  Manage connection references

Usage:
  ppds connection-references [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  list                List connection references
  get <name>          Get a connection reference by logical name
  flows <name>        List flows that use a connection reference
  connections <name>  Show bound connection for a connection reference
  analyze             Analyze flow-connection reference relationships (orphan detection)
```

## `ppds connection-references analyze`

```text
Description:
  Analyze flow-connection reference relationships (orphan detection)

Usage:
  ppds connection-references analyze [options]

Options:
  -s, --solution <solution>              Filter by solution unique name
  --orphans-only                         Only show orphaned relationships
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Environment URL override
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds connection-references connections`

```text
Description:
  Show bound connection for a connection reference

Usage:
  ppds connection-references connections <name> [options]

Arguments:
  <name>  The logical name of the connection reference

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Environment URL override
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds connection-references flows`

```text
Description:
  List flows that use a connection reference

Usage:
  ppds connection-references flows <name> [options]

Arguments:
  <name>  The logical name of the connection reference

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Environment URL override
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds connection-references get`

```text
Description:
  Get a connection reference by logical name

Usage:
  ppds connection-references get <name> [options]

Arguments:
  <name>  The logical name of the connection reference

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Environment URL override
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds connection-references list`

```text
Description:
  List connection references

Usage:
  ppds connection-references list [options]

Options:
  -s, --solution <solution>              Filter by solution unique name
  --unbound                              Only show connection references without a bound connection
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Environment URL override
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

