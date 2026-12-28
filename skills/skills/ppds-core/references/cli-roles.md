# `ppds roles` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.1. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.1**. On another version, the command's own `--help` decides.

## `ppds roles`

```text
Description:
  Manage security roles

Usage:
  ppds roles [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  list           List security roles
  show <role>    Show role details and assigned users
  assign <role>  Assign a role to a user
  remove <role>  Remove a role from a user
```

## `ppds roles assign`

```text
Description:
  Assign a role to a user

Usage:
  ppds roles assign <role> [options]

Arguments:
  <role>  Role ID (GUID) or name. A name must match exactly one role of --business-unit when given; otherwise one role of the user's business unit with no different role of that name elsewhere, or one role of any business unit where the environment allows roles of other business units

Options:
  -u, --user <user>                      [Required] User ID (GUID) or domain name
  --business-unit <business-unit>        Business unit (name or ID) of the role, when the role is given by name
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

## `ppds roles list`

```text
Description:
  List security roles

Usage:
  ppds roles list [options]

Options:
  --filter <filter>                      Filter by role name
  -p, --profile <profile>                Authentication profile to use
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds roles remove`

```text
Description:
  Remove a role from a user

Usage:
  ppds roles remove <role> [options]

Arguments:
  <role>  Role ID (GUID) or name. A name must match exactly one role the user holds (of --business-unit, when given)

Options:
  -u, --user <user>                      [Required] User ID (GUID) or domain name
  --business-unit <business-unit>        Business unit (name or ID) of the role, when the role is given by name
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

## `ppds roles show`

```text
Description:
  Show role details and assigned users

Usage:
  ppds roles show <role> [options]

Arguments:
  <role>  Role ID (GUID) or name. A name must match exactly one root role, or one role of --business-unit

Options:
  --business-unit <business-unit>        Business unit (name or ID) of the role, when the role is given by name
  -p, --profile <profile>                Authentication profile to use
  -e, -env, --environment <environment>  Target environment (name, URL, or ID)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

