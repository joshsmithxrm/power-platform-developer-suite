# `ppds plugins` — command and flag reference

<!-- GENERATED from `ppds ... --help` output, CLI version 2.0.0-rc.3. -->
<!-- Do not edit by hand. Regenerate: python tools/capture_cli_help.py && python tools/generate_flag_tables.py -->

Captured verbatim from PPDS CLI **2.0.0-rc.3**. On another version, the command's own `--help` decides.

## `ppds plugins`

```text
Description:
  Plugin registration management: extract, deploy, register, diff, list, get, clean, download, update, unregister, enable, disable

Usage:
  ppds plugins [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  extract                         Extract plugin step/image attributes from an assembly (.dll) or plugin package (.nupkg) to JSON configuration. Works against Dataverse-supported .NET Framework plugin assemblies and net462/net471/net48 plugin package assets regardless of how the CLI is packaged (single-file, self-contained, or framework-dependent).
  deploy                          Deploy plugin registrations to environment. The registration file "version" selects the contract: missing or 1.0 preserves omitted optional step/image properties on update (diff compares an omitted step filteringAttributes or image attributes against none, as 1.4.2 did, and does not compare the others; to have deploy clear a field, remove it from the step or image and list it in resetFields); 2.0 resets omitted optional properties to PPDS defaults and re-reads the result with diff after a real deploy (verification drift exits 1; verification that could not be completed exits 12; a failed deploy exits with its own non-zero code, see the exit code table in the CLI README). secureConfiguration is write-only under both versions: written when supplied, preserved when omitted, never read back or compared, and it cannot be cleared by omitting it (supplying "" writes an empty value).
  register                        Register plugin components: assembly, package, type, step, image
  diff                            Compare managed registration fields against environment state. Under a missing or 1.0 registration version, step filteringAttributes and image attributes are always compared, an unset value as none (as in PPDS 1.4.2), so a stored value the file does not set is drift (exit 1); other omitted optional properties are not compared and are listed in a notice. Exit codes: 0 match, 1 drift, 12 incomplete (the comparison could not be completed; the result is unknown); other failures exit with their own non-zero code (see the exit code table in the CLI README).
  list                            List registered plugins in the environment
  get <type> <name-or-id>         Get details for a specific plugin entity
  clean                           Remove registrations that are not in the configuration. Version 1.0/missing: delete orphaned steps and now-empty unconfigured types. Version 2.0: delete only owned images not listed on configured steps (every configured step needs an explicit images list); steps and types are never deleted, and orphaned steps stay drift (deploy verification exits 1) until removed with 'ppds plugins unregister step <step-id>' (add --cascade if it has images). Secure configuration of configured steps is never read or changed; version 1.0 removes an orphaned step's secure configuration record together with that step.
  download                        Download plugin assembly or package binary from Dataverse
  update                          Update existing plugin registrations
  unregister <type> <name-or-id>  Unregister plugin entities from Dataverse
  enable <step-name-or-id>        Enable a plugin processing step
  disable <step-name-or-id>       Disable a plugin processing step
```

## `ppds plugins clean`

```text
Description:
  Remove registrations that are not in the configuration. Version 1.0/missing: delete orphaned steps and now-empty unconfigured types. Version 2.0: delete only owned images not listed on configured steps (every configured step needs an explicit images list); steps and types are never deleted, and orphaned steps stay drift (deploy verification exits 1) until removed with 'ppds plugins unregister step <step-id>' (add --cascade if it has images). Secure configuration of configured steps is never read or changed; version 1.0 removes an orphaned step's secure configuration record together with that step.

Usage:
  ppds plugins clean [options]

Options:
  --config <config>                      [Required] Path to registrations.json
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  --dry-run                              Preview deletions without applying
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins deploy`

```text
Description:
  Deploy plugin registrations to environment. The registration file "version" selects the contract: missing or 1.0 preserves omitted optional step/image properties on update (diff compares an omitted step filteringAttributes or image attributes against none, as 1.4.2 did, and does not compare the others; to have deploy clear a field, remove it from the step or image and list it in resetFields); 2.0 resets omitted optional properties to PPDS defaults and re-reads the result with diff after a real deploy (verification drift exits 1; verification that could not be completed exits 12; a failed deploy exits with its own non-zero code, see the exit code table in the CLI README). secureConfiguration is write-only under both versions: written when supplied, preserved when omitted, never read back or compared, and it cannot be cleared by omitting it (supplying "" writes an empty value).

Usage:
  ppds plugins deploy [options]

Options:
  --config <config>                      [Required] Path to registrations.json
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>              Solution unique name. Overrides value in configuration file.
  --clean                                Version 1.0/missing: delete orphaned steps. Version 2.0: delete only owned images not listed on configured steps; orphaned steps are kept and reported as drift (exit 1) until removed with 'ppds plugins unregister step <step-id>' (add --cascade if it has images)
  --dry-run                              Preview changes without applying
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins diff`

```text
Description:
  Compare managed registration fields against environment state. Under a missing or 1.0 registration version, step filteringAttributes and image attributes are always compared, an unset value as none (as in PPDS 1.4.2), so a stored value the file does not set is drift (exit 1); other omitted optional properties are not compared and are listed in a notice. Exit codes: 0 match, 1 drift, 12 incomplete (the comparison could not be completed; the result is unknown); other failures exit with their own non-zero code (see the exit code table in the CLI README).

Usage:
  ppds plugins diff [options]

Options:
  --config <config>                      [Required] Path to registrations.json
  --include-hidden                       Include hidden registration steps in this read-only comparison
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins disable`

```text
Description:
  Disable a plugin processing step

Usage:
  ppds plugins disable <step-name-or-id> [options]

Arguments:
  <step-name-or-id>  Step name or GUID to disable

Options:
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

## `ppds plugins download`

```text
Description:
  Download plugin assembly or package binary from Dataverse

Usage:
  ppds plugins download [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  assembly <name-or-id>  Download a plugin assembly DLL
  package <name-or-id>   Download a plugin package (nupkg)
```

## `ppds plugins enable`

```text
Description:
  Enable a plugin processing step

Usage:
  ppds plugins enable <step-name-or-id> [options]

Arguments:
  <step-name-or-id>  Step name or GUID to enable

Options:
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

## `ppds plugins extract`

```text
Description:
  Extract plugin step/image attributes from an assembly (.dll) or plugin package (.nupkg) to JSON configuration. Works against Dataverse-supported .NET Framework plugin assemblies and net462/net471/net48 plugin package assets regardless of how the CLI is packaged (single-file, self-contained, or framework-dependent).

Usage:
  ppds plugins extract [options]

Options:
  --input <input>                                [Required] Path to assembly (.dll) or plugin package (.nupkg)
  -o, --output <output>                          Output file path (default: registrations.json in input directory)
  -s, --solution <solution>                      Solution unique name to add components to
  --overwrite                                    Replace an existing file instead of merging into it
  --stdout                                       Print the configuration instead of writing the file. It is what would be written, so it is merged with an existing file unless --overwrite is given
  --reference-dir <reference-dir>                Additional directory to search for referenced assemblies (repeatable). Use when a plugin's dependencies live outside the input assembly's own folder.
  --registration-version <registration-version>  Registration contract: 1.0 (legacy: deploy preserves omitted optional properties) or 2.0 (deploy resets omitted optional properties to PPDS defaults; extraction does not inherit earlier file overrides); an existing file keeps its version unless you give this option, and a new file gets 2.0. secureConfiguration is never written to the output; it is write-only (never read back or compared), and under either version deploy preserves it when omitted, so it cannot be cleared by omission
  -q, --quiet                                    Show only warnings and errors
  -v, --verbose                                  Show detailed output including debug messages
  --debug                                        Show trace-level diagnostic output
  --correlation-id <correlation-id>              Correlation ID for distributed tracing
  -f, --output-format <Text|Json>                Output format [default: Text]
  -?, -h, --help                                 Show help and usage information
```

## `ppds plugins get`

```text
Description:
  Get details for a specific plugin entity

Usage:
  ppds plugins get <type> <name-or-id> [options]

Arguments:
  <type>        Entity type: assembly, package, type, step, image
  <name-or-id>  Entity name or GUID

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

## `ppds plugins list`

```text
Description:
  List registered plugins in the environment

Usage:
  ppds plugins list [options]

Options:
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -a, --assembly <assembly>              Filter by assembly name (classic DLL plugins)
  -pkg, --package <package>              Filter by package name or unique name (NuGet plugin packages)
  --include-hidden                       Include hidden steps (excluded by default)
  --include-microsoft                    Include Microsoft.* assemblies (excluded by default, except Microsoft.Crm.ServiceBus)
  --all                                  Show all plugins (equivalent to --include-hidden --include-microsoft)
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins register`

```text
Description:
  Register plugin components: assembly, package, type, step, image

Usage:
  ppds plugins register [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  assembly <path>  Register a plugin assembly (DLL)
  package <path>   Register a plugin package (NuGet)
  type <assembly>  Register a plugin type within an assembly
  step <type>      Register a processing step for a plugin type
  image <step>     Register an image for a processing step
```

## `ppds plugins unregister`

```text
Description:
  Unregister plugin entities from Dataverse

Usage:
  ppds plugins unregister <type> <name-or-id> [options]

Arguments:
  <type>        The type of entity to unregister: assembly, package, type, step, image
  <name-or-id>  Name or GUID of the entity to unregister

Options:
  --cascade                              Also delete everything registered under it: types, steps and images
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

## `ppds plugins update`

```text
Description:
  Update existing plugin registrations

Usage:
  ppds plugins update [command] [options]

Options:
  -?, -h, --help  Show help and usage information

Commands:
  assembly <name> <path>  Update assembly content with new DLL
  package <name> <path>   Update package content with new nupkg
  step <name-or-id>       Update step properties
  image <name-or-id>      Update image properties
```

## `ppds plugins download assembly`

```text
Description:
  Download a plugin assembly DLL

Usage:
  ppds plugins download assembly <name-or-id> [options]

Arguments:
  <name-or-id>  Assembly name or GUID

Options:
  -o, --output <output>                  [Required] Output file path or directory
  --overwrite                            Replace the file if it exists
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins download package`

```text
Description:
  Download a plugin package (nupkg)

Usage:
  ppds plugins download package <name-or-id> [options]

Arguments:
  <name-or-id>  Package name, unique name, or GUID

Options:
  -o, --output <output>                  [Required] Output file path or directory
  --overwrite                            Replace the file if it exists
  -p, --profile <profile>                Authentication profile name
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins register assembly`

```text
Description:
  Register a plugin assembly (DLL)

Usage:
  ppds plugins register assembly <path> [options]

Arguments:
  <path>  Path to the plugin assembly DLL file

Options:
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>              Solution unique name. Overrides value in configuration file.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins register image`

```text
Description:
  Register an image for a processing step

Usage:
  ppds plugins register image <step> [options]

Arguments:
  <step>  Step name or GUID to attach the image to

Options:
  --name <name>                          [Required] Image name. If the step already has an image with that name, the command stops without writing
  --type <type>                          [Required] Image type: pre, post, or both
  --attributes <attributes>              Comma-separated list of attributes to include (all if not specified)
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

## `ppds plugins register package`

```text
Description:
  Register a plugin package (NuGet)

Usage:
  ppds plugins register package <path> [options]

Arguments:
  <path>  Path to the plugin package (.nupkg) file

Options:
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>              Solution unique name. Overrides value in configuration file.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins register step`

```text
Description:
  Register a processing step for a plugin type

Usage:
  ppds plugins register step <type> [options]

Arguments:
  <type>  Plugin type name (fully qualified) or GUID, or a service endpoint name or GUID for a serviceEndpoint handler

Options:
  --message <message>                            [Required] SDK message name (Create, Update, Delete, etc.)
  --entity <entity>                              [Required] Primary entity logical name
  --stage <stage>                                [Required] Pipeline stage: PreValidation, PreOperation, or PostOperation
  --mode <mode>                                  Execution mode: Sync or Async [default: Sync]
  --rank <rank>                                  Execution order (1-999999) [default: 1]
  --filtering-attributes <filtering-attributes>  Comma-separated list of attributes that trigger this step (for Update message)
  --name <name>                                  Step display name (auto-generated if not specified). If the plug-in type already has a step with that name, the command stops without writing
  --secure-config <secure-config>                Secure configuration string (write-only, not stored in source control)
  --event-handler-type <event-handler-type>      Event handler type: pluginType or serviceEndpoint [default: pluginType]
  -p, --profile <profile>                        Authentication profile name
  --confirm-env <confirm-env>                    Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>          Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>                      Solution unique name. Overrides value in configuration file.
  -q, --quiet                                    Show only warnings and errors
  -v, --verbose                                  Show detailed output including debug messages
  --debug                                        Show trace-level diagnostic output
  --correlation-id <correlation-id>              Correlation ID for distributed tracing
  -f, --output-format <Text|Json>                Output format [default: Text]
  -?, -h, --help                                 Show help and usage information
```

## `ppds plugins register type`

```text
Description:
  Register a plugin type within an assembly

Usage:
  ppds plugins register type <assembly> [options]

Arguments:
  <assembly>  Assembly name or GUID containing the plugin type

Options:
  --typename <typename>                  [Required] Fully qualified type name (namespace.classname)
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

## `ppds plugins update assembly`

```text
Description:
  Update assembly content with new DLL

Usage:
  ppds plugins update assembly <name> <path> [options]

Arguments:
  <name>  Assembly name
  <path>  Path to the assembly DLL

Options:
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>              Solution unique name. Overrides value in configuration file.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins update image`

```text
Description:
  Update image properties

Usage:
  ppds plugins update image <name-or-id> [options]

Arguments:
  <name-or-id>  Image name or GUID

Options:
  --attributes <attributes>              Comma-separated list of attributes to include in the image
  --name <name>                          New name for the image
  --type <type>                          Image type: pre, post, or both
  --reset-fields <reset-fields>          Fields to clear or return to their default (attributes, description)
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

## `ppds plugins update package`

```text
Description:
  Update package content with new nupkg

Usage:
  ppds plugins update package <name> <path> [options]

Arguments:
  <name>  Package name or unique name
  <path>  Path to the .nupkg file

Options:
  -p, --profile <profile>                Authentication profile name
  --confirm-env <confirm-env>            Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>  Override the environment URL. Takes precedence over profile's bound environment.
  -s, --solution <solution>              Solution unique name. Overrides value in configuration file.
  -q, --quiet                            Show only warnings and errors
  -v, --verbose                          Show detailed output including debug messages
  --debug                                Show trace-level diagnostic output
  --correlation-id <correlation-id>      Correlation ID for distributed tracing
  -f, --output-format <Text|Json>        Output format [default: Text]
  -?, -h, --help                         Show help and usage information
```

## `ppds plugins update step`

```text
Description:
  Update step properties

Usage:
  ppds plugins update step <name-or-id> [options]

Arguments:
  <name-or-id>  Step name or GUID

Options:
  --mode <mode>                                  Execution mode: Sync or Async
  --stage <stage>                                Pipeline stage: PreValidation, PreOperation, or PostOperation
  --rank <rank>                                  Execution order (1-999999)
  --filtering-attributes <filtering-attributes>  Comma-separated list of attributes that trigger this step
  --description <description>                    Step description
  --can-be-bypassed                              Whether this step can be bypassed via BypassBusinessLogicExecution
  --can-use-readonly                             Whether this step can use a read-only database connection
  --invocation-source <invocation-source>        Pipeline invocation source: Parent or Child
  --reset-fields <reset-fields>                  Fields to clear or return to their default, by configuration name, for example filteringAttributes
  -p, --profile <profile>                        Authentication profile name
  --confirm-env <confirm-env>                    Confirm writing to this environment, by its full URL. Not needed for a sandbox, developer or trial environment, unless it is saved as Production
  -e, -env, --environment <environment>          Override the environment URL. Takes precedence over profile's bound environment.
  -q, --quiet                                    Show only warnings and errors
  -v, --verbose                                  Show detailed output including debug messages
  --debug                                        Show trace-level diagnostic output
  --correlation-id <correlation-id>              Correlation ID for distributed tracing
  -f, --output-format <Text|Json>                Output format [default: Text]
  -?, -h, --help                                 Show help and usage information
```

