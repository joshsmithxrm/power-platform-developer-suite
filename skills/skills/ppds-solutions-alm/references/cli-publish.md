# `ppds publish` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.3. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.3**. On another version, the command's own `--help` decides.

## `ppds publish`

```text
Description:
  Publish Dataverse customizations

Usage:
  ppds publish [<names>...] [options]

Arguments:
  <names>  Web resource names, partial names, or GUIDs to publish

Options:
  --all                                  Publish all customizations (PublishAllXml). Cannot combine with other flags.
  -t, --type <type>                      Component type to publish. Required when specifying resources or --solution. Supported: webresource, entity
  -s, --solution <solution>              Publish all components of the specified type in this solution
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

