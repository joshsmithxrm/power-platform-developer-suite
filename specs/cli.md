# CLI

**Status:** Implemented
**Last Updated:** 2026-01-23
**Code:** src/PPDS.Cli/Commands/ | src/PPDS.Cli/Infrastructure/EnvironmentAliasPolicy.cs | tests/PPDS.Cli.Tests/Infrastructure/ | tests/PPDS.LiveTests/Cli/ | tests/PPDS.LiveTests/Infrastructure/FixtureProcessInterruption.cs
**Surfaces:** CLI

---

## Overview

The PPDS CLI provides a command-line interface for Power Platform development operations. Built on System.CommandLine, it offers 18 command groups for managing authentication, querying Dataverse, deploying plugins, and automating DevOps workflows. All commands delegate to Application Services for business logic, ensuring consistency with the RPC interface.

### Goals

- **Scriptable Operations**: Every Dataverse operation available as a command with JSON output mode
- **Self-Documenting**: Commands describe themselves via `--help`; no separate manual needed
- **Pipeline-Friendly**: Stdout for data, stderr for operational messages; enables `| jq` workflows

### Non-Goals

- Individual command documentation (self-documenting via `--help`)
- Application Services internals (covered in [architecture.md](./architecture.md))

---

## Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                        Program.cs                            │
│                    (Entry point, routing)                    │
└───────────────────────────┬─────────────────────────────────┘
                            │
        ┌───────────────────┼───────────────────┐
        ▼                   ▼                   ▼
┌───────────────┐   ┌───────────────┐   ┌───────────────┐
│ AuthCommand   │   │ DataCommand   │   │ PluginsCommand│  ... 15 more
│ Group         │   │ Group         │   │ Group         │
└───────┬───────┘   └───────┬───────┘   └───────┬───────┘
        │                   │                   │
        ▼                   ▼                   ▼
┌─────────────────────────────────────────────────────────────┐
│                     GlobalOptions                            │
│            (--quiet, --verbose, --debug, -f)                 │
└───────────────────────────┬─────────────────────────────────┘
                            │
        ┌───────────────────┼───────────────────┐
        ▼                   ▼                   ▼
┌───────────────┐   ┌───────────────┐   ┌───────────────┐
│ IOutputWriter │   │ProfileService │   │ExceptionMapper│
│ (text/json)   │   │Factory        │   │ (exit codes)  │
└───────────────┘   └───────────────┘   └───────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| `Program.cs` | Entry point, command registration, default help |
| Command Groups | Static factories creating related commands |
| `GlobalOptions` | Shared options (verbosity, output format, correlation ID) |
| `IOutputWriter` | Output formatting (text vs JSON) |
| `ProfileServiceFactory` | DI container creation with Dataverse connection |
| `ExceptionMapper` | Maps exceptions to structured errors and exit codes |

### Dependencies

- Depends on: [architecture.md](./architecture.md) for Application Services
- Depends on: [connection-pooling.md](./connection-pooling.md) for Dataverse access
- Depends on: [authentication.md](./authentication.md) for profile management

---

## Specification

### Core Requirements

1. All commands must support `--output-format json` for scripting
2. Stdout contains only data; stderr contains operational messages
3. Commands return structured exit codes for automation
4. Long operations must accept `CancellationToken` for Ctrl+C handling
5. Commands must validate inputs before connecting to Dataverse
6. The text table of `query sql`, `query fetch` and `query history execute` prints an id (a value that is a GUID) whole and shortens long values in other columns. A result with a single column prints every value whole. A long value does not widen the header, the separator or other rows. An id longer than 68 characters (the longest standard GUID text) is printed exactly as it is and makes only its own row wider. The layout does not depend on the terminal width, so a table can be wider than the terminal

### Entry Point

The CLI entry point ([`Program.cs:39-95`](../src/PPDS.Cli/Program.cs#L39-L95)) handles three modes:

1. **Help**: No arguments show root command help
2. **Help Mode**: `--help`, `-h`, `--version` → skips version header
3. **CLI Mode**: Arguments present → executes command with version header

### Command Registration

Commands are explicitly registered in [`Program.cs:59-84`](../src/PPDS.Cli/Program.cs#L59-L84):

```csharp
rootCommand.Subcommands.Add(AuthCommandGroup.Create());
rootCommand.Subcommands.Add(DataCommandGroup.Create());
rootCommand.Subcommands.Add(PluginsCommandGroup.Create());
// ... 15 more groups
```

Hidden internal commands appear only when `PPDS_INTERNAL=1` (line 81-84).

### Primary Flows

**Command Execution Flow:**

1. **Parse**: System.CommandLine parses arguments and validates
2. **Validate**: Command validators check cross-field constraints
3. **Connect**: `ProfileServiceFactory` creates service provider with connection pool
4. **Execute**: Command calls Application Service method
5. **Format**: `IOutputWriter` formats result based on output format
6. **Exit**: Return appropriate exit code

**Example** ([`SqlCommand.cs:104-218`](../src/PPDS.Cli/Commands/Query/SqlCommand.cs#L104-L218)):

```csharp
await using var serviceProvider = await ProfileServiceFactory.CreateFromProfileAsync(
    profile, environment, verbose, debug, deviceCodeCallback, cancellationToken);

var sqlQueryService = serviceProvider.GetRequiredService<ISqlQueryService>();
var result = await sqlQueryService.ExecuteAsync(request, cancellationToken);

writer.WriteSuccess(result);
return ExitCodes.Success;
```

### Constraints

- Maximum two levels of command nesting (e.g., `query history list`)
- Commands must not hold console lock during async operations
- All file paths must be validated before Dataverse operations

---

## Core Types

### GlobalOptions

Shared CLI options added via `AddToCommand()` ([`GlobalOptions.cs:19-110`](../src/PPDS.Cli/Infrastructure/GlobalOptions.cs#L19-L110)):

```csharp
public static class GlobalOptions
{
    public static readonly Option<bool> Quiet;      // -q: warnings only
    public static readonly Option<bool> Verbose;    // -v: debug messages
    public static readonly Option<bool> Debug;      // trace output
    public static readonly Option<OutputFormat> OutputFormat;  // -f: text|json|csv
    public static readonly Option<string?> CorrelationId;      // distributed tracing
}
```

Options are mutually exclusive (validated at line 80-91).

### GlobalOptionValues

Parsed option values ([`GlobalOptions.cs:115-146`](../src/PPDS.Cli/Infrastructure/GlobalOptions.cs#L115-L146)):

```csharp
public sealed class GlobalOptionValues
{
    public bool Quiet { get; init; }
    public bool Verbose { get; init; }
    public bool Debug { get; init; }
    public OutputFormat OutputFormat { get; init; }
    public string? CorrelationId { get; init; }
    public bool IsJsonMode => OutputFormat == OutputFormat.Json;
}
```

### OutputFormat

Output modes ([`OutputFormat.cs:6-16`](../src/PPDS.Cli/Commands/OutputFormat.cs#L6-L16)):

| Format | Purpose |
|--------|---------|
| `Text` | Human-readable output (default) |
| `Json` | Machine-readable, pipeable to `jq` |
| `Csv` | Spreadsheet-compatible for query results |

### IOutputWriter

Output abstraction ([`IOutputWriter.cs:20-71`](../src/PPDS.Cli/Infrastructure/Output/IOutputWriter.cs#L20-L71)):

```csharp
public interface IOutputWriter
{
    bool DebugMode { get; }
    bool IsJsonMode { get; }
    void WriteResult<T>(CommandResult<T> result);
    void WriteSuccess<T>(T data);
    void WriteError(StructuredError error);
    void WritePartialSuccess<T>(T data, IEnumerable<ItemResult> results);
    void WriteMessage(string message);
    void WriteWarning(string message);
}
```

Implementations:
- `TextOutputWriter` - Colored console output, respects `NO_COLOR`
- `JsonOutputWriter` - Structured JSON with schema versioning

---

## Command Groups

The CLI organizes 80+ commands into 18 groups:

| Group | Commands | Purpose |
|-------|----------|---------|
| `auth` | create, list, select, delete, update, name, clear, who | Profile management |
| `env` | list, select, show | Environment discovery |
| `data` | export, import, copy, analyze, schema, users, load, update, delete, truncate | Data operations |
| `plugins` | extract, deploy, register, diff, list, get, clean, download, update, unregister | Plugin lifecycle |
| `plugin-traces` | list, get, delete, settings, timeline, related | Trace log access |
| `query` | fetch, sql, history (subgroup) | FetchXML/SQL execution |
| `metadata` | entities, entity, attributes, keys, relationships, optionset, optionsets | Schema inspection |
| `solutions` | list, get, export, import, publish, components, url | Solution management |
| `import-jobs` | list, get, data, url, wait | Import monitoring |
| `environment-variables` | list, get, set, export, url | Environment variables |
| `flows` | list, get, url | Power Automate flows |
| `connections` | list, get | Connection management |
| `connection-references` | list, get, analyze, connections, flows | Connection references |
| `deployment-settings` | generate, validate, sync | ALM settings files |
| `users` | list, show, roles | User management |
| `roles` | list, show, assign, remove | Security roles |
| `serve` | (daemon mode) | RPC server for IDE |
| `docs` | (opens documentation) | Documentation link |

### Command Group Pattern

Groups use static factory pattern ([`AuthCommandGroup.cs:30-44`](../src/PPDS.Cli/Commands/Auth/AuthCommandGroup.cs#L30-L44)):

```csharp
public static class AuthCommandGroup
{
    public static Command Create()
    {
        var command = new Command("auth", "Manage authentication profiles");
        command.Subcommands.Add(CreateCreateCommand());
        command.Subcommands.Add(CreateListCommand());
        // ... more subcommands
        return command;
    }
}
```

### Shared Options Pattern

Groups define reusable options as static fields:

```csharp
public static readonly Option<string?> ProfileOption = new("--profile", "-p");
public static readonly Option<string?> EnvironmentOption = new("--environment", "-env");
```

Commands add these explicitly to maintain flexibility.

### Compatible environment alias transition

Existing `-e` meanings remain unchanged: depending on the command,
it can select an entity, an entity list, or an environment. Prefer `--entity`,
`--entities`, and `--environment` in scripts. Every existing `--environment`
option also accepts `-env`; this does not add `-e` where it was unsupported.

An actual parsed `-e` option selecting an entity or entity list emits one fixed
deprecation notice on stderr. Environment `-e`, literal values, unknown options,
and values after `--` do not create an entity notice. Option values are never
used to infer the meaning of an alias and are not printed in the notice. Help
for the deprecated entity aliases identifies the replacement long option.

No working alias is reassigned or removed (the only aliases removed are the dead
shared-option aliases described below). Use `--environment` or `-env` for environments.

Other short aliases (for example `-f` for `--output-format`, `--file` or `--force`) also differ between
commands today. `CliEnvironmentAliasTests.CompleteTree_ShortAliasesDoNotClashAcrossCommandsBeyondLegacyAllowlist`
records this cross-command state as an exact allowlist: it aggregates every short alias over the whole tree and
fails when an alias gains a new long name or a new clashing alias appears. It does not detect a new command that
reuses an already-listed alias and long-name pair.

Same-command clashes are gone (#1536). Previously 18 commands bound one short alias to both a command-specific
option and a shared option (`-f`: `--force` or `--file` vs `--output-format`; `-v`: `--view` vs `--verbose`); the
command-specific option won at parse time and the shared alias was dead but still shown in `--help`.
`ShortAliasShadowPolicy.Apply` (run from `Program.CreateRootCommand` after `EnvironmentAliasPolicy.Apply`) walks
the whole tree and, on any command that uses the shared `GlobalOptions` instances and where a command-specific
option registered before the shared option owns a short alias the shared option also carries, replaces the shared
option with a per-command twin that has the long name only. (System.CommandLine gives a duplicated alias to the
first-registered option, so when the shared option is registered first the policy leaves both in place and the
same-command guard test fails.) Commands that build their own `--output-format`/`--verbose` instead of using the
shared instances are not changed by the policy; a same-command clash there is not fixed automatically and fails
`EveryCommand_ShortAliasesAreNeverBoundTwice`. The shared options
are single static instances (`GlobalOptions.Verbose`, `OutputFormat`, ...), so the alias cannot be removed from the
instance; `GlobalOptions.GetValues` and the mutual-exclusion validator resolve the twin by long name. No alias
changes meaning, and the long forms (`--output-format`, `--verbose`) work everywhere. The generated CLI reference
pages (`scripts/docs-gen/cli-reflect`) build each command group through its factory, so the generator applies
`EnvironmentAliasPolicy` and `ShortAliasShadowPolicy` to what it builds and the pages match `--help`.

`Program.CreateRootCommand(bool includeInternal)` constructs the complete command
tree without running startup diagnostics, command actions, authentication, or
profile access. Main passes the existing `PPDS_INTERNAL=1` condition, applies the
policy before required-option help styling, and emits notices after parsing.
The policy uses public parser results and typed options; it does not inspect
nonpublic token members or use global string-based option lookup.

| AC | Contract | Test | Status |
|----|----------|------|--------|
| AC-ALIAS-01 | Preserve every command path and existing `-e` role/value | CliEnvironmentAliasTests.LegacyInventory_IsCaptured, RealLegacyShortAlias_KeepsItsBoundValue; exact before/fixed inventory comparison | Pending validation |
| AC-ALIAS-02 | Existing environment options accept `-env` and their long spelling | CliEnvironmentAliasTests.EveryEnvironmentOption_ExposesConsistentEnvAlias, RealEnvironmentSpellings_Agree | Pending validation |
| AC-ALIAS-03 | Migration aliases have unique bindings throughout the real tree | CliEnvironmentAliasTests.CompleteTree_MigrationAliasesHaveUniqueBindings | Pending validation |
| AC-ALIAS-04 | Actual entity `-e` tokens, including attached and repeated uses, warn once | CliEnvironmentAliasTests.ActualShortAlias_WarnsOnlyForEntityRoles, RepeatedMixedAliases_StillWarnOnce, AttachedShortAlias_Warns; EnvironmentAliasPolicyTests.RepeatedListAliases_WarnOnceInEitherOrder | Pending validation |
| AC-ALIAS-05 | Values and environment aliases do not create entity notices | CliEnvironmentAliasTests.NonLegacyTokenShapes_DoNotWarn; EnvironmentAliasPolicyTests.RealEnvironmentValues_DoNotBecomeEntityRoles, OtherOptionLiteralValues_DoNotBecomeEntityOptionTokens, Terminator_KeepsLegacyLookingValuesAsArguments | Pending validation |
| AC-ALIAS-06 | Notice writes only stderr and omits input values | CliEnvironmentAliasTests.ProductionWarningOverload_UsesOnlyStderr | Pending validation |
| AC-ALIAS-07 | Pure construction preserves the optional internal group and all registrations | CliEnvironmentAliasTests.PureFactory_ExistsAndControlsInternalGroup; registration source comparison | Pending validation |
| AC-ALIAS-08 | Help and guidance state the replacement long options | CliEnvironmentAliasTests.HelpMigration_IsVisible; source review of this section | Pending validation |
| AC-ALIAS-09 | Reapplying the policy preserves names, aliases, descriptions and unsupported short forms | EnvironmentAliasPolicyTests.Apply_IsIdempotentAndRetainsUnsupportedShortAlias | Pending validation |
| AC-ALIAS-10 | Across the whole tree, a short alias is bound only to its allowlisted set of long options (the recorded set of existing clashes, tracked in #1536 and #1671: `-e` plus `-a -c -f -i -l -m -n -o -p -s -t -u -v`); a new clashing alias or a new long name for a listed alias fails | CliEnvironmentAliasTests.CompleteTree_ShortAliasesDoNotClashAcrossCommandsBeyondLegacyAllowlist | ✅ |
| AC-ALIAS-11 | No command binds one short alias to more than one of its own options (empty allowlist). The shared option's shadowed alias is removed on exactly the 18 formerly clashing commands (exact `command|alias|owner|shared` keys, derived from the pre-policy tree); the command-specific option still owns the alias, parsing is identical before and after the policy, the long forms still work, a shared option registered first is left alone, and rendered help and generated reference pages list each short alias once | CliEnvironmentAliasTests.EveryCommand_ShortAliasesAreNeverBoundTwice, ShadowedAliasRemoval_CoversExactlyTheFormerSameCommandClashes, ShadowedAliasRemoval_DoesNotChangeParsing_ComparedWithPrePolicyTree, TwinOnViews_KeepsMutualExclusionAndOtherSharedOptions, TwinOnPluginsUnregister_KeepsOutputFormatValidationAndDefault, ShortAliasShadowPolicy_AppliedTwice_ChangesNothing, RenderedHelp_ListsEachShortAliasOnce, DoubleBoundShortAlias_ParserOutcome_IsCharacterized; ShortAliasShadowPolicyTests (QuietTwin_IsBuiltWhenCommandSpecificOptionOwnsMinusQ, CsvCapableOutputFormatTwin_KeepsCsvAndResolvesThroughHelpers, OwnerRegisteredBeforeSharedOption_SharedAliasIsStripped, SharedOptionRegisteredBeforeOwner_IsLeftAloneSoTheGuardCanFail, TwinLeafUnderParentCarryingSharedOptions_ReadsTheLeafsOutputFormat); CliReflectRealAssemblyTests.GeneratedPage_ListsEachShortAliasOnce | ✅ |

---

## Error Handling

### Exit Codes

Standard exit codes ([`ExitCodes.cs:6-46`](../src/PPDS.Cli/Infrastructure/Errors/ExitCodes.cs#L6-L46)):

| Code | Constant | Meaning |
|------|----------|---------|
| 0 | `Success` | Operation completed |
| 1 | `PartialSuccess` | Some records failed |
| 2 | `Failure` | Could not complete |
| 3 | `InvalidArguments` | Bad input |
| 4 | `ConnectionError` | Dataverse unreachable |
| 5 | `AuthError` | Authentication failed |
| 6 | `NotFoundError` | Resource not found |
| 7 | `MappingRequired` | Auto-mapping incomplete |
| 8 | `ValidationError` | Schema mismatch |
| 9 | `Forbidden` | Managed component protection |
| 10 | `PreconditionFailed` | State prevents operation |
| 11 | `ConfirmationRequired` | Interactive confirmation needed but stdin is redirected; use `--force` |
| 12 | `Incomplete` | `data import` and `data copy` require verification of unconfirmed writes before retry. For other commands, the check could not be completed; the result is unknown (neither match nor drift). Used by `plugins diff` (0 match, 1 drift, 12 incomplete), version 2.0 `plugins deploy` post-deploy verification, and schema-delete dependency checks, both for `--dry-run` and for a real delete that is refused (blocked is 10) |

For `data import` and `data copy`, an optional unresolved lookup can be omitted with `--skip-unresolved-lookups`. User mapping takes priority for immediate lookups. A confirmed write supplies the mapped ID. If this import tried to write the referenced row and could not confirm it, the lookup is unresolved. Otherwise the importer sends the source ID, including for filtered rows, skipped tables and rows still being processed. Deferred lookups require a confirmed write for both rows. With stop-on-error, a row rejected for an immediate lookup stops the import before any row of its table is sent. A rejection for a deferred lookup stops it after the primary writes and before any deferred update. The importer counts and lists every withheld link. A skipped source table or filtered source row is an expected skip. An unconfirmed source write or unresolved target makes the import unsuccessful. For a role it did not try to write, the importer checks the target by role ID.

### Exception Mapping

`ExceptionMapper` converts exceptions to exit codes:

```csharp
catch (Exception ex)
{
    var error = ExceptionMapper.Map(ex, context: "operation", debug: globalOptions.Debug);
    writer.WriteError(error);
    return ExceptionMapper.ToExitCode(ex);
}
```

### Error Output

Errors flow to stderr with structured format:

**Text mode:**
```
Error: Profile 'dev' not found
  Target: dev
  Code: Profile.NotFound (debug only)
```

**JSON mode:**
```json
{
  "version": "1.0",
  "success": false,
  "error": {
    "code": "Profile.NotFound",
    "message": "Profile 'dev' not found",
    "target": "dev"
  }
}
```

### Recovery Strategies

| Error Category | Recovery |
|----------------|----------|
| `Auth.*` | Re-run `auth create` or `auth select` |
| `Connection.Throttled` | Wait and retry (automatic via pool) |
| `Validation.*` | Fix input and retry |
| `*.NotFound` | Verify resource exists |

---

## Design Decisions

### Why Static Factories Over Inheritance?

**Context:** Command frameworks often use base classes with virtual methods for common behavior.

**Decision:** Commands use static factory methods (`Create()`) that return fully-configured `Command` instances.

**Consequences:**
- Positive: No inheritance hierarchy to maintain; each command is self-contained
- Positive: Easy to understand; entire command defined in one method
- Negative: More boilerplate for adding global options to each command

### Why Explicit Option Registration?

**Context:** System.CommandLine doesn't support true global options that automatically apply to all subcommands.

**Decision:** Each command explicitly calls `GlobalOptions.AddToCommand(command)`.

**Consequences:**
- Positive: Commands can opt out of specific options (e.g., skip `--output-format`)
- Positive: Clear what options each command supports
- Negative: Repetitive; easy to forget adding global options

### Why Stdout/Stderr Separation?

**Context:** Users want to pipe command output to tools like `jq` or redirect to files.

**Decision:** Data goes to stdout; operational messages (progress, warnings) go to stderr.

**Test results:**
| Scenario | Result |
|----------|--------|
| `ppds query sql "SELECT..." \| jq` | Works: only JSON data reaches jq |
| `ppds data export > file.csv` | Works: progress messages don't corrupt file |

**Alternatives considered:**
- Single stream with markers: Rejected - breaks simple piping
- Silent by default: Rejected - loses valuable progress feedback

**Consequences:**
- Positive: Unix pipeline compatibility
- Positive: Redirect data without losing progress
- Negative: Must be careful where code writes output

### Why Version Header on Stderr?

**Context:** Showing version helps diagnostics but shouldn't interfere with output.

**Decision:** Version header (`ppds vX.Y.Z - connected as...`) writes to stderr on every command except help/version.

**Consequences:**
- Positive: Log files include version for debugging
- Positive: Doesn't affect piped output
- Negative: Slightly noisy for quick commands

---

## Extension Points

### Adding a New Command Group

1. **Create group file** in `src/PPDS.Cli/Commands/{GroupName}/{GroupName}CommandGroup.cs`
2. **Implement factory method:**

```csharp
public static class MyCommandGroup
{
    public static Command Create()
    {
        var command = new Command("my-group", "Description");
        command.Subcommands.Add(CreateListCommand());
        return command;
    }

    private static Command CreateListCommand()
    {
        var command = new Command("list", "List items");
        GlobalOptions.AddToCommand(command);
        command.SetAction(async (parseResult, ct) => { /* ... */ });
        return command;
    }
}
```

3. **Register** in `Program.cs`:
```csharp
rootCommand.Subcommands.Add(MyCommandGroup.Create());
```

### Adding a Command to Existing Group

1. **Create command factory method** in the group file
2. **Add to group's `Create()` method:**
```csharp
command.Subcommands.Add(CreateNewCommand());
```

### Adding a Global Option

1. **Add option** to `GlobalOptions.cs`
2. **Add to `AddToCommand()`** method
3. **Add property** to `GlobalOptionValues`
4. **Update `GetValues()`** to read the option

---

## Configuration

### Environment Variables

| Variable | Purpose |
|----------|---------|
| `NO_COLOR` | Disables colored output (standard) |
| `PPDS_INTERNAL` | Shows internal/debug commands when `=1` |

### User Configuration

User preferences stored in `~/.ppds/settings.json`:

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| `defaultProfile` | string | null | Profile to use when `--profile` omitted |
| `defaultOutputFormat` | string | "text" | Default for `--output-format` |

---

## Testing

### Acceptance Criteria

- [ ] All commands support `--help` with accurate descriptions
- [ ] `--output-format json` produces valid, parseable JSON
- [ ] Exit codes match documented meanings
- [ ] Ctrl+C cancels long-running operations cleanly
- [ ] Commands work with piped input/output

### CLI fixture process interruption

CLI E2E commands have a command deadline and optional caller cancellation. After successful process dispatch, an exception (including output initialization/drain failure) permanently marks that fixture instance as requiring manual review before attempting shutdown. Termination uses the shared fixture helper with a fresh 30-second stop-wait deadline independent of cancelled operation tokens. The wait remains bounded even if an adapter ignores cancellation. Kill/probe/wait/report failures do not replace the original operation failure or its causal stack. Caller cancellation remains cancellation; a command deadline remains a timeout, classified before shutdown.

An observed parent exit does not prove every descendant exited or a Dataverse request rolled back. Remote outcome remains unknown. Subsequent CLI commands and automatic cleanup (including direct SDK and test-local finally paths) are prohibited for that instance, even after confirmed parent exit. Local files, isolated config and known cleanup ownership IDs are retained for manual recovery. Diagnostics record safe paths, failure types and stop outcomes, never raw command arguments, environment values or captured output. A command cancelled before launch does not enter this state. Normal nonzero CLI exits retain their complete CliResult.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-PROCESS-01 | Caller cancellation and command timeout retain their distinct primary outcome through bounded stop; stop uses a fresh 30-second deadline even when exit/drain ignores cancellation. | CliProcessShutdownTests.TimeoutKeepsPrimaryAndBoundsUnconfirmedStop, CallerCancellationPreservesExceptionAndStack | ✅ |
| AC-PROCESS-02 | Mark unknown before stop; kill/probe/wait races and faults cannot replace primary failure, and confirmed exit never authorizes retry or cleanup. | CliProcessShutdownTests.QuarantinePrecedesStopAndBlocksFollowup; FixtureProcessInterruptionTests.ExitDuringKillPreservesPrimaryAndConfirmsExit, ConfirmedExitStillSuppressesCleanupAndPreservesPrimary | ✅ |
| AC-PROCESS-03 | Every existing CLI cleanup path honors the instance gate before CLI/SDK cleanup or local deletion; retained ownership/config evidence survives and cleanup refusal cannot mask the test failure. | CliProcessShutdownTests.CleanupGateRetainsOwnedArtifactsAndIds, PluginCleanupSkipsAfterInterruptedBody, ExistingAccountDisposersSkipInjectedSdkCleanup, ModelDrivenAppDisposerSkipsCleanup, FinallyCleanupPreservesPrimaryAndRetainsCustomArtifact | ✅ |
| AC-PROCESS-04 | Post-start initialization/output failures use bounded stop; normal output/nonzero exits and pre-start cancellation retain their behavior. | CliProcessShutdownTests.PostStartFailureIsPreserved, NativeChildTimeoutIsStopped, NativeChildNormalExitCapturesOutput, PreCancelledCommandDoesNotLaunch | ✅ |
| AC-PROCESS-05 | Timeout/refusal/evidence diagnostics omit argument/secret/output contents; evidence failure cannot replace primary failure or clear the gate. | CliProcessShutdownTests.DiagnosticsOmitArgumentsAndEvidenceFailurePreservesPrimary | ✅ |

### Test Categories

| Category | Filter | Purpose |
|----------|--------|---------|
| Unit | `--filter Category!=Integration` | Command parsing, validation |
| Integration | `--filter Category=Integration` | Live Dataverse commands |

### Test Examples

```csharp
[Fact]
public void SqlCommand_Validates_ExactlyOneSource()
{
    var result = new RootCommand()
        .Parse("query sql --file a.sql --stdin");

    Assert.Contains("Only one SQL source allowed", result.Errors[0].Message);
}

[Fact]
public void GlobalOptions_Validates_MutuallyExclusive()
{
    var result = new RootCommand()
        .Parse("query sql --quiet --verbose");

    Assert.Contains("mutually exclusive", result.Errors[0].Message);
}

[Fact]
public async Task ExitCode_IsAuthError_WhenProfileNotFound()
{
    var exitCode = await Program.Main(new[] { "query", "sql", "-p", "nonexistent" });

    Assert.Equal(ExitCodes.AuthError, exitCode);
}
```

---

## Related Specs

- [architecture.md](./architecture.md) - Application Services that commands delegate to
- [authentication.md](./authentication.md) - Profile management commands use these
- [connection-pooling.md](./connection-pooling.md) - How commands connect to Dataverse
- [mcp.md](./mcp.md) - MCP server shares Application Services with CLI

---

## Changelog

| Date | Change |
|------|--------|
| 2026-03-18 | Added Surfaces frontmatter, Changelog per spec governance |

## Roadmap

- Tab completion support for common shells (bash, zsh, PowerShell)
- Interactive prompts for missing required options
- Command aliasing in user configuration
