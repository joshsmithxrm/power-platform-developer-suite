# MCP Server

**Status:** Implemented
**Last Updated:** 2026-11-01
**Code:** [src/PPDS.Mcp/](../src/PPDS.Mcp/)
**Surfaces:** MCP

---

## Overview

The MCP (Model Context Protocol) server exposes Power Platform/Dataverse capabilities to AI assistants. Tools cover authentication, environment management, schema discovery, queries, plugin debugging and bounded form authoring through the MCP protocol over stdio. The tool attributes are the authoritative inventory.

### Captured session targets and form authoring

The host initializes `McpToolContext` before accepting requests, capturing the explicitly selected profile or current default. External profile edits cannot redirect the running session. Every operation captures identity and current environment together. An allowlisted `ppds_env_select` updates only future session operations and retains resolved environment metadata; it does not update the user's saved active profile or dispose pools used by overlapping calls. `ppds_auth_who` reports the same captured current target, including an explicit startup environment override.

Environment selection checks explicit URLs against the captured current target and session allowlist **before** creating an authenticated direct resolver. Malformed or disallowed URLs never fall through to discovery. Name/ID selection uses discovery metadata only, then checks the resolved URL; it does not connect directly to a selected organization while resolving a name. The final session switch rechecks policy after asynchronous resolution. This is a target-selection boundary, not a general network-egress sandbox.

| AC | Requirement | Test | Status |
|---|---|---|---|
| MCP-AC-01 | Reject disallowed/malformed explicit URLs before any direct resolver or discovery call, including schemeless Dataverse hosts. | `McpEnvironmentSelectionTests.RejectedUrl_DoesNotResolveOrSwitch` | ✅ |
| MCP-AC-02 | Permit current/allowlisted URLs with captured profile identity, preserving cancellation and rechecking the final target. | `McpEnvironmentSelectionTests.AllowedUrl_UsesCapturedProfileAndNormalizedTarget`, `Cancellation_DoesNotSwitch`, `ResolvedDifferentTarget_IsRejected` | ✅ |
| MCP-AC-03 | Resolve names through discovery only and by exact match only (part of a name or URL selects nothing, `Connection.EnvironmentNotFound`), refuse a name more than one environment carries (`Connection.AmbiguousEnvironment`), and reject disallowed resolved targets without connecting to them. | `McpEnvironmentSelectionTests.NameSelection_UsesDiscoveryOnly`, `AmbiguousName_DoesNotSwitch`, `PartialName_IsEnvironmentNotFound_AndDoesNotSwitch`, `DuplicateName_IsAmbiguousEnvironment_ListingBoth`, `DiscoveryCancellation_DoesNotSwitch`, `UnsupportedNameAuthentication_DoesNotResolve` | ✅ |

`ppds_forms_list`, `ppds_forms_get`, `ppds_forms_add_field`, and `ppds_forms_publish` delegate to `IFormService`. Add-field requires stable form/section IDs and the fingerprint from a fresh unpublished read. It supports a write-free preview and saves/verifies a draft without publishing. Publication requires `confirmPublishEntity` equal to the table logical name and publishes all pending changes for that table; verification covers the selected form. `confirmEnvironment` acknowledges the exact protected target, separately from publication scope and environment switching. See [form AC-39–47](feat-forms-commands.md#safe-mcp-authoring-surface) and [environment confirmation](environment-confirmation.md) for the acceptance/test mapping. Live managed validation remains pending until the opt-in fixture harness passes.

### Goals

- **AI Integration**: Enable AI assistants to query and analyze Dataverse data naturally
- **Full Dataverse Access**: Expose metadata, querying, and plugin diagnostics through MCP tools
- **Performance**: Maintain long-lived connection pools across tool invocations

### Non-Goals

- HTTP transport (stdio only for security in IDE contexts)
- Write operations to Dataverse (read-only tools)
- Custom tool registration at runtime (tools are statically discovered)

---

## Architecture

```
┌──────────────────────────────────────────────────────────────────────────┐
│                         MCP Client (Claude Code, etc.)                    │
│                              stdin/stdout                                 │
└────────────────────────────────┬─────────────────────────────────────────┘
                                 │ MCP Protocol (JSON-RPC)
                                 ▼
┌──────────────────────────────────────────────────────────────────────────┐
│                    MCP Server (ModelContextProtocol.Server)               │
│  ┌────────────────────────────────────────────────────────────────────┐  │
│  │                 Tool Discovery & Dispatch                           │  │
│  │  [McpServerToolType] classes auto-discovered via reflection         │  │
│  │  [McpServerTool(Name = "ppds_*")] methods invoked per request       │  │
│  └────────────────────────────────────────────────────────────────────┘  │
│                                 │                                         │
│  ┌──────────────────────────────┴────────────────────────────────────┐   │
│  │                     McpToolContext                                 │   │
│  │  ┌──────────────┐ ┌──────────────────┐ ┌───────────────────────┐  │   │
│  │  │ GetActive    │ │ GetPoolAsync     │ │ CreateServiceProvider │  │   │
│  │  │ ProfileAsync │ │ (cached pools)   │ │ Async (full DI)       │  │   │
│  │  └──────────────┘ └────────┬─────────┘ └───────────────────────┘  │   │
│  └────────────────────────────┼──────────────────────────────────────┘   │
│                               │                                           │
│  ┌────────────────────────────┴──────────────────────────────────────┐   │
│  │              IMcpConnectionPoolManager                             │   │
│  │  ConcurrentDictionary<"profiles|url", Lazy<Task<CachedPoolEntry>>>│   │
│  │  5-minute timeout for device code flow                             │   │
│  └────────────────────────────┬──────────────────────────────────────┘   │
│                               │                                           │
└──────────────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌──────────────────────────────────────────────────────────────────────────┐
│                    PPDS.Dataverse + PPDS.Auth                             │
│  IDataverseConnectionPool, IQueryExecutor, IMetadataQueryService, etc.        │
└──────────────────────────────────────────────────────────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| `Program.cs` | Entry point, DI registration, stdout→stderr redirection |
| `IMcpConnectionPoolManager` | Caches connection pools by profile+environment key |
| `McpConnectionPoolManager` | Race-safe pool creation with `Lazy<Task<T>>` pattern |
| `McpToolBase` | Abstract base class for all tools: parameter validation before service provider |
| `McpToolContext` | Unified context for tools: profiles, pools, service provider |
| `ProfileConnectionSourceAdapter` | Bridges `ProfileConnectionSource` → `IConnectionSource` |
| 32 Tool classes | Individual MCP tool implementations (all inherit `McpToolBase`) |

### Dependencies

- Depends on: [authentication.md](./authentication.md) (profiles, credential providers)
- Depends on: [connection-pooling.md](./connection-pooling.md) (IDataverseConnectionPool, pool patterns)
- Depends on: [query.md](./query.md) (IQueryExecutor, SQL transpilation)

---

## Session Configuration

### Command-Line Arguments

| Argument | Description |
|----------|-------------|
| `--profile <name>` | Lock to a specific profile (default: current active) |
| `--environment <url>` | Lock to a specific environment (default: profile's default) |
| `--allow-writes` | Allow the writing tools for this session. Without it the session is read-only (#1786) |
| `--read-only` | The default, stated explicitly: every writing tool is refused. Refused together with `--allow-writes` |
| `--allowed-env <url>` | Repeatable. Restrict environment switching to these URLs only |
| `--log-level <level>` or `--log-level=<level>` | Minimum log level (Trace, Debug, Information, Warning, Error, Critical, None); overrides `PPDS_MCP_LOG_LEVEL` |
| `--version` | Print the package version to stdout and exit 0 without starting the server, whatever else is given |

**Read-only by default (#1786).** This settles the default left open in #1718: the decision is recorded on #1786 (2026-12-03, taken under the maintainer's standing instruction for the 2.0 milestone). The server is read-only unless `--allow-writes` is given. In a read-only session every writing tool (the ten `ppds_metadata_*` authoring tools, `ppds_environment_variables_set`, `ppds_plugin_traces_delete`, `ppds_web_resources_publish`, `ppds_forms_add_field` except with `dryRun: true`, `ppds_forms_publish`, and SQL DML in `ppds_query_sql`) is refused with `Environment.ReadOnly` and a message that ends "Writes are refused unless the server is started with --allow-writes."; nothing is sent to Dataverse. `ppds_query_sql` runs only SELECT in either mode: with `--allow-writes` an INSERT, UPDATE or DELETE is still never run (#2085). The mode is read from the arguments once, copied into `McpToolContext` when it is created, and cannot be changed by a tool call; the server serves no resources or prompts. `--allow-writes` is a switch: it takes effect only as an argument of its own, spelled exactly, in a position where it is not the value of another option, so a misspelled, merged or swallowed argument can only lose write capability, never gain it. `--read-only` is still accepted and means the default; giving both is refused. Breaking: a configuration that expects to write must add `--allow-writes`.

**Writing tools confirm their target (#1720).** With `--allow-writes`, every writing tool (the same list, without `ppds_query_sql`, which sends no DML) takes `confirmEnvironment` and calls the shared `IEnvironmentConfirmationService`, the one the form tools use, before the service that writes is resolved. The tools other than the form tools do it through `McpToolBase.ConfirmEnvironmentAsync`, right after their service scope is created; the form tools pass the value to `IFormService`, which calls the same service. What is compared: the value, normalised by `EnvironmentConfirmationService.NormalizeUrl` (scheme and host lower-cased, trailing slash dropped, a URL with credentials, query or fragment refused), with the URL of the environment this call targets, captured when its scope is created (the startup environment, or the one chosen with `ppds_env_select`), normalised the same way. Not a display name, unique name or environment ID. A value that differs is refused with `Environment.ConfirmationTargetMismatch` whatever the protection; a value that is not such a URL with `Environment.InvalidConfirmationUrl`. Without a value, the first write in the session to an environment whose protection, read from the local environment configuration, is not Development (type Production, an explicit Production or Test protection, or no saved type) is refused with `Environment.ConfirmationRequired`. Every refusal comes before the writing service or the connection pool is resolved, so nothing is sent to Dataverse. An accepted acknowledgement lasts, in memory, for that session, identity, environment and protection, across the writing tools; another environment needs its own. Exception (maintainer decision D6): `ppds_plugin_traces_delete` (every mode), `ppds_web_resources_publish` and `ppds_forms_publish` delete, or write many records or components in one call, so they call `McpToolBase.ConfirmEnvironmentEveryCallAsync` and need `confirmEnvironment` on every call to such an environment; an earlier acknowledgement does not cover them, and a missing value is `Environment.ConfirmationRequired` before the writing service is resolved. Every other writer creates or updates one record or component per call. A dry run (`dryRun: true`) needs none and does not compare a value passed with it. `--allowed-env` does not authorise writing. A call that is accepted sends exactly what it sent before. Breaking: an agent writing to such an environment must pass `confirmEnvironment` on its first write.

These are the only arguments the server accepts, spelled exactly as shown (#1718). Any other argument refuses start-up before the server reads a single request: the server writes a message naming the argument and the accepted ones to stderr (never stdout, which is reserved for the protocol) and exits with code 3. Refused are an unknown or differently cased option (`--readonly`, `--Read-Only`, `--Allow-Writes`), a positional argument, a value given to `--allow-writes` or `--read-only` (`--read-only=true`, `--allow-writes=true`), `--allow-writes` together with `--read-only`, the `--name=value` form of `--profile`, `--environment` or `--allowed-env`, a missing value, a value that is not valid for its option, and a repeat of any argument except `--allowed-env`. A value is valid only in these forms: `--profile` takes a profile name as the profile store accepts names (a letter or digit, then letters, digits, spaces, hyphens or underscores, ending with a letter or digit, at most 30 characters) or a profile index (`1` or `[1]`); the displayed form `[1] Name` is refused, because the profile is looked up by the index alone and the name would be ignored. `--environment` and `--allowed-env` take an absolute `http` or `https` URL without credentials, query or fragment (which the server requires of them later), whose host is a DNS name or an IP address, with no whitespace, control character, zero-width or other format character, or non-ASCII dash anywhere in the value; a port is allowed, and at most one path segment, the on-premises organisation name, made of ASCII letters, digits, `.`, `_` and `-` and starting with a letter or digit (so `https://org.crm.dynamics.com/--read-only`, a missing space, is refused). `--log-level` takes a level name in any case or its number `0` to `6`, with nothing around it. So a misplaced option given as a value (`--profile --read-only`, `--allowed-env -read-only`, `--allowed-env https://--read-only/`, the same with an en dash, a minus sign or another dash, or after a space) is refused. A `--profile` name or index that is valid but matches no profile starts the server, but every tool then fails with an error naming the requested profile, so nothing reaches Dataverse. The refusal names the option, what it expects and the value received. The arguments are not passed to the .NET host, so the host's own command-line configuration reads none of them.

### Session Isolation Model

- Profile and environment are resolved once at first tool invocation
- External profile changes (CLI, Extension) do not affect the MCP session
- `ppds_env_select` is restricted to the `--allowed-env` allowlist (or disabled if no allowlist)

See also: [CONSTITUTION.md — Session Laws](./CONSTITUTION.md#session-laws)

### Example Configurations

**Development (writes allowed):**

```json
{
  "command": "ppds-mcp-server",
  "args": ["--profile", "Dev", "--allow-writes"]
}
```

**Multi-environment (restricted, read-only):**

```json
{
  "command": "ppds-mcp-server",
  "args": [
    "--profile", "Dev",
    "--environment", "https://contoso-dev.crm.dynamics.com",
    "--allowed-env", "https://contoso-dev.crm.dynamics.com",
    "--allowed-env", "https://contoso-test.crm.dynamics.com"
  ]
}
```

**Production read-only (`--read-only` is the default, stated explicitly):**

```json
{
  "command": "ppds-mcp-server",
  "args": [
    "--profile", "Prod",
    "--read-only"
  ]
}
```

### Security Model

- Configuration is set by the user at MCP client configuration time
- The AI agent cannot modify the allowlist or the write mode
- If no args are provided, the safest defaults apply: current active profile, its default environment, no switching, every writing tool refused

---

## Specification

### Core Requirements

1. **Stdout reserved for MCP protocol**: All console output redirected to stderr before any logging
2. **Auto-discovery of tools**: Classes with `[McpServerToolType]` discovered at startup
3. **Long-lived pools**: Connection pools persist across tool invocations within a session
4. **Profile-environment isolation**: Separate pools for each profile+environment combination
5. **Strict start-up arguments**: An argument the server does not accept refuses start-up on stderr with exit code 3 before the host is built (see [Command-Line Arguments](#command-line-arguments))
6. **Read-only unless `--allow-writes`**: Only an exact, stand-alone `--allow-writes` makes the session writable, so a misspelled, merged or swallowed argument never starts a writable server (#1786)

### Primary Flows

**Tool Invocation:**

1. **Request received**: MCP client sends JSON-RPC request over stdin
2. **Tool dispatched**: Framework matches tool name to `[McpServerTool]` method
3. **Context accessed**: Tool uses `McpToolContext` to get profile/pool/services
4. **Operation executed**: Tool calls Dataverse services via DI
5. **Response returned**: Result serialized as JSON via stdout

**Pool Creation:**

1. **First tool request**: `GetPoolAsync()` called for profile+environment
2. **Cache miss**: `Lazy<Task<CachedPoolEntry>>` created and added to dictionary
3. **Pool built**: ProfileConnectionSource created, wrapped, registered with DI
4. **Cached**: Subsequent requests return same pool immediately
5. **Timeout**: 5-minute timeout allows device code authentication

### Constraints

- Maximum pool size: 52 connections per Application User
- Pool creation timeout: 5 minutes (device code flow)
- Tool results must be JSON-serializable
- All tools must be stateless across invocations

### Validation Rules

| Parameter | Rule | Error |
|-----------|------|-------|
| `sql` (QuerySqlTool) | Non-empty string | "The 'sql' parameter is required" |
| `fetchXml` (QueryFetchTool) | Non-empty string | "The 'fetchXml' parameter is required" |
| `maxRows` | 1-5000 | Clamped silently |
| `environmentUrl` | Non-empty, valid URL | "Environment URL is required" |
| Active profile | Must exist | "No active profile configured" |
| Selected environment | Must be set | "No environment selected" |

---

## Core Types

### IMcpConnectionPoolManager

Manages cached connection pools keyed by profile+environment combination ([`IMcpConnectionPoolManager.cs:10-38`](../src/PPDS.Mcp/Infrastructure/IMcpConnectionPoolManager.cs#L10-L38)).

```csharp
public interface IMcpConnectionPoolManager : IAsyncDisposable
{
    Task<IDataverseConnectionPool> GetOrCreatePoolAsync(
        IReadOnlyList<string> profileNames,
        string environmentUrl,
        Action<DeviceCodeInfo>? deviceCodeCallback = null,
        CancellationToken cancellationToken = default);

    void InvalidateProfile(string profileName);
    void InvalidateEnvironment(string environmentUrl);
}
```

### McpToolContext

Shared context injected into all tools providing access to profiles and pools ([`McpToolContext.cs:24-229`](../src/PPDS.Mcp/Infrastructure/McpToolContext.cs#L24-L229)).

```csharp
public sealed class McpToolContext
{
    Task<AuthProfile> GetActiveProfileAsync(CancellationToken ct);
    Task<IDataverseConnectionPool> GetPoolAsync(CancellationToken ct);
    Task<ServiceProvider> CreateServiceProviderAsync(CancellationToken ct);
    void InvalidateEnvironment(string environmentUrl);
}
```

### Usage Pattern

```csharp
[McpServerToolType]
public sealed class ExampleTool : McpToolBase
{
    public ExampleTool(McpToolContext context) : base(context) { }

    [McpServerTool(Name = "ppds_example")]
    public async Task<ExampleResult> ExecuteAsync(
        [Description("parameter description")] string param,
        CancellationToken ct = default)
    {
        await using var sp = await CreateScopeAsync(ct, (nameof(param), param));
        var service = sp.GetRequiredService<IExampleService>();
        return await service.DoWorkAsync(param, ct);
    }
}
```

`CreateScopeAsync` validates required parameters (null/empty throws) before creating the service provider. Tools with no required params call `CreateScopeAsync(ct)` with no param tuples.

---

## API/Contracts

### Available Tools

| Tool | Name | Purpose |
|------|------|---------|
| AuthWhoTool | `ppds_auth_who` | Get current profile, identity, token status |
| EnvListTool | `ppds_env_list` | List accessible Dataverse environments |
| EnvSelectTool | `ppds_env_select` | Select target environment for queries |
| QuerySqlTool | `ppds_query_sql` | Execute SQL queries (transpiled to FetchXML) |
| QueryFetchTool | `ppds_query_fetch` | Execute FetchXML queries directly |
| MetadataEntityTool | `ppds_metadata_entity` | Get entity metadata (forms, views, relationships) |
| DataSchemaTool | `ppds_data_schema` | Get entity attributes with types and constraints |
| DataAnalyzeTool | `ppds_data_analyze` | Analyze entity data (counts, samples) |
| PluginsListTool | `ppds_plugins_list` | List registered plugin assemblies and types |
| PluginTracesListTool | `ppds_plugin_traces_list` | List plugin trace logs with filtering |
| PluginTracesGetTool | `ppds_plugin_traces_get` | Get detailed trace by ID |
| PluginTracesTimelineTool | `ppds_plugin_traces_timeline` | Build execution timeline from correlation ID |

### Example Request/Response

**ppds_query_sql**

Request:
```json
{
    "sql": "SELECT name, revenue FROM account WHERE statecode = 0 ORDER BY revenue DESC",
    "maxRows": 10
}
```

Response:
```json
{
    "entityName": "account",
    "columns": [
        { "logicalName": "name", "dataType": "String" },
        { "logicalName": "revenue", "dataType": "Money" }
    ],
    "records": [
        { "name": "Contoso Ltd", "revenue": { "value": 1000000, "formatted": "$1,000,000.00" } }
    ],
    "count": 1,
    "moreRecords": false,
    "executedFetchXml": "<fetch top=\"10\">...</fetch>",
    "executionTimeMs": 42
}
```

---

## Error Handling

### Error Types

| Error | Condition | Recovery |
|-------|-----------|----------|
| `InvalidOperationException` | No active profile | Run `ppds auth create` |
| `InvalidOperationException` | No environment selected | Run `ppds env select <url>` |
| `TimeoutException` | Pool creation timeout (5 min) | Retry; check device code flow |
| `ArgumentException` | Invalid/missing parameters | Check tool description for requirements |
| `SqlParseException` | Invalid SQL syntax | Fix SQL query |
| `Environment.ReadOnly` | A write tool (or SQL DML) called in a session started without `--allow-writes` (#1786); the message ends by naming `--allow-writes`. Write tools refuse before creating a service scope, so before any connection. `ppds_query_sql` creates its service scope first (the connection pool is registered in it but not opened), then parses the SQL and refuses DML, so no sign-in, network call or Dataverse request happens before the refusal | Do not retry; the session cannot write. The operator restarts the server with `--allow-writes` if writing is intended |
| `Environment.ConfirmationRequired` | The first write in a session to an environment whose protection is not Development, called without `confirmEnvironment` (#1720). Refused before the writing service or connection pool is resolved | Pass `confirmEnvironment` set to the environment's URL, as `ppds_auth_who` reports it, after checking that it is the intended target |
| `Environment.ConfirmationTargetMismatch` | `confirmEnvironment` is not the URL of the environment this call targets, whatever its protection (#1720). Refused before anything is sent | Check the session's target with `ppds_auth_who`; do not copy the URL from the error into a retry without that check |
| `Operation.NotFound` | The named environment variable (`ppds_environment_variables_get`, `ppds_environment_variables_set`), connection reference, import job or plugin trace does not exist; the CLI reports the same code for these cases. `ppds_environment_variables_set` reports a missing variable this way, not as a result with `success: false` (the daemon's `environmentVariables/set` still answers `success: false`) | Check the name or ID with the matching list tool |
| `WebResource.NotFound` | `ppds_web_resources_get` finds no web resource with that ID, on either path (`published: true` or the default `published: false`; the CLI's code for a missing web resource). A read that fails is not reported this way: it keeps its own code (`Connection.Throttled`, `Connection.Timeout`, `Connection.Failed`, `Auth.Expired`, `Auth.InsufficientPermissions` or `External.ServiceUnavailable`) (#2010) | Check the ID with `ppds_web_resources_list` |
| `External.ServiceUnavailable` (`ppds_web_resources_get`) | The web resource exists but its content did not come back: a text resource (or one whose type the reply does not state) returned without content, a null published reply, or a null, wrongly typed or entity-less draft reply. Never reported as `WebResource.NotFound` or as a result with no `content`. A binary resource without content is still a metadata-only result with a `note`, and empty text is `content: ""` (#2084) | Retry the read; do not treat the resource as missing or empty |
| `Connection.EnvironmentNotFound` | `ppds_env_select` with a name that no discovered environment matches (the daemon's `env/select` uses the same code) | Check the name with `ppds_env_list` |

### Recovery Strategies

- **Profile errors**: User must configure profile via CLI before using MCP
- **Pool timeout**: Check network; device code may require browser interaction
- **Query errors**: Tool returns structured error message for AI to interpret

### Edge Cases

| Scenario | Expected Behavior |
|----------|-------------------|
| Multiple callers request same pool | Second caller awaits first caller's creation |
| Pool creation fails | Failed entry removed from cache; next caller retries |
| Environment changed mid-session | `InvalidateEnvironment()` clears cached pool |
| Profile deleted | `InvalidateProfile()` removes all pools using that profile |

---

## Design Decisions

### Why Stdio Transport?

**Context:** MCP servers can use stdio or HTTP transport.

**Decision:** Use stdio exclusively.

**Rationale:**
- IDE integration: Claude Code runs as subprocess with direct pipe access
- Security: No exposed HTTP port on user machine
- Simplicity: No need for port management, TLS, or authentication

**Consequences:**
- Positive: Zero network configuration required
- Negative: Cannot serve multiple clients simultaneously

### Why Profile-Keyed Pool Caching?

**Context:** Tools need connection pools, but creating pools is expensive (authentication, MSAL token acquisition).

**Decision:** Captured-session pools are keyed by a hash of the captured profile snapshot plus canonical environment URL. They never reload a mutable profile name. The legacy multi-profile API retains its sorted-name cache key for existing callers.

**Implementation:** The pool manager ([`McpConnectionPoolManager.cs:31`](../src/PPDS.Mcp/Infrastructure/McpConnectionPoolManager.cs#L31)) uses `ConcurrentDictionary<string, Lazy<Task<CachedPoolEntry>>>`.

**Cache key formats:** captured session `"{profile_snapshot_hash}|{canonical_url}"`; legacy API `"{sorted_profiles}|{canonical_url}"`.

**Alternatives considered:**
- Per-request pools: Rejected—too slow (authentication overhead per request)
- Single global pool: Rejected—different profiles may target different environments

**Consequences:**
- Positive: Fast subsequent tool calls (cached pool reuse)
- Negative: Memory usage grows with unique profile+environment combinations

### Why Lazy<Task<T>> for Pool Creation?

**Context:** Multiple concurrent tool calls may request the same pool simultaneously.

**Decision:** Use `Lazy<Task<T>>` with `LazyThreadSafetyMode.ExecutionAndPublication` ([`McpConnectionPoolManager.cs:93-95`](../src/PPDS.Mcp/Infrastructure/McpConnectionPoolManager.cs#L93-L95)).

**Rationale:**
- First caller initiates creation, subsequent callers await same Task
- Prevents duplicate authentication attempts
- Device code callback captured by first caller, shared with others

**Consequences:**
- Positive: Race-safe, single authentication attempt per key
- Negative: First caller's cancellation token cannot cancel creation for others

### Why 5-Minute Pool Creation Timeout?

**Context:** Device code flow requires user to visit URL and authenticate.

**Decision:** Default timeout of 5 minutes ([`McpConnectionPoolManager.cs:29`](../src/PPDS.Mcp/Infrastructure/McpConnectionPoolManager.cs#L29)).

**Rationale:**
- Device code typically expires in 15 minutes
- 5 minutes provides reasonable user experience
- On timeout, cache entry removed for retry

**Consequences:**
- Positive: Allows interactive authentication flows
- Negative: Long-running requests tie up resources

---

## Extension Points

### Adding a New Tool

1. **Create tool class** in `src/PPDS.Mcp/Tools/`
2. **Add attributes**: `[McpServerToolType]` on class, `[McpServerTool]` on method
3. **Inherit `McpToolBase`**: Constructor calls `base(context)`
4. **Define result type**: JSON-serializable class with `[JsonPropertyName]`
5. **A tool that writes**: refuse when `Context.IsReadOnly` before creating the scope, take `string? confirmEnvironment = null` described by `ConfirmEnvironmentDescription`, call `ConfirmEnvironmentAsync` after `CreateScopeAsync` and before resolving the service that writes (`ConfirmEnvironmentEveryCallAsync` with `ConfirmEnvironmentEveryCallDescription` if the tool deletes, or writes many records or components in one call), and add the tool to the writer lists in `ReadOnlyAndNotFoundErrorTests` and `WriteToolEnvironmentConfirmationTests` (#1720)

**Example skeleton:**

```csharp
[McpServerToolType]
public sealed class NewOperationTool : McpToolBase
{
    public NewOperationTool(McpToolContext context) : base(context) { }

    [McpServerTool(Name = "ppds_new_operation")]
    [Description("Description of what this tool does")]
    public async Task<NewOperationResult> ExecuteAsync(
        [Description("Parameter description")] string param,
        CancellationToken cancellationToken = default)
    {
        await using var sp = await CreateScopeAsync(cancellationToken,
            (nameof(param), param));
        // Implementation
        return new NewOperationResult { /* ... */ };
    }
}

public sealed class NewOperationResult
{
    [JsonPropertyName("field")]
    public string Field { get; set; } = "";
}
```

---

## Configuration

| Setting | Type | Required | Default | Description |
|---------|------|----------|---------|-------------|
| Profile | File | Yes | `~/.ppds/profiles.json` | Active profile determines credentials |
| Log level | Arg / Env | No | Warning | Minimum log level (`--log-level`, else `PPDS_MCP_LOG_LEVEL`) |
| Max pool size | Code | No | 52 | Connections per Application User |
| Pool timeout | Code | No | 5 min | Device code flow timeout |

---

## Testing

### Acceptance Criteria

- [ ] Tool auto-discovery finds all attributed tools at startup
- [ ] Pool reuse: Second query reuses cached pool (no re-authentication)
- [ ] Pool isolation: Different profiles get different pools
- [ ] Invalidation: `InvalidateProfile()` removes correct pools
- [ ] Timeout: Pool creation fails gracefully after 5 minutes
- [ ] Stdout purity: No logging or output corrupts MCP protocol

### Edge Cases

| Scenario | Input | Expected Output |
|----------|-------|-----------------|
| No profile configured | Any tool | InvalidOperationException with guidance |
| SQL syntax error | `ppds_query_sql("SELEC...")` | InvalidOperationException with parse error |
| Empty result set | Valid query, no matches | `{ records: [], count: 0 }` |
| Large result capped | Query returning 10000 rows | Capped to `maxRows` (default 100, max 5000) |

### Test Examples

```csharp
[Fact]
public async Task GetOrCreatePoolAsync_ConcurrentCalls_SingleCreation()
{
    // Arrange
    var creationCount = 0;
    var manager = new McpConnectionPoolManager(
        loadProfilesAsync: async _ =>
        {
            Interlocked.Increment(ref creationCount);
            await Task.Delay(100); // Simulate slow creation
            return CreateTestProfileCollection();
        });

    // Act - 10 concurrent requests for same pool
    var tasks = Enumerable.Range(0, 10)
        .Select(_ => manager.GetOrCreatePoolAsync(
            new[] { "test" }, "https://test.crm.dynamics.com"));
    var pools = await Task.WhenAll(tasks);

    // Assert
    Assert.Equal(1, creationCount);
    Assert.All(pools, p => Assert.Same(pools[0], p));
}
```

---

## Related Specs

- [authentication.md](./authentication.md) - Profile and credential management used by MCP
- [connection-pooling.md](./connection-pooling.md) - Pool infrastructure MCP builds upon
- [query.md](./query.md) - Query execution and SQL transpilation
- [dataverse-services.md](./dataverse-services.md) - Metadata and plugin trace services

---

## Changelog

| Date | Change |
|------|--------|
| 2026-03-18 | Added Surfaces frontmatter, Changelog per spec governance |
| 2026-12-03 | Read-only refusals and not-found outcomes have their own error codes (#1719) |
| 2026-12-03 | Any server argument not in the Command-Line Arguments table refuses start-up (#1718). The server is read-only unless `--allow-writes` is given; `--read-only` means the default and is refused together with `--allow-writes`; every writing tool, including the form writes, refuses with `Environment.ReadOnly` naming `--allow-writes` (#1786) |
| 2026-12-04 | Every writing tool takes `confirmEnvironment` and calls the shared environment confirmation service, as the form tools did; what is compared and when a write is refused are stated under Command-Line Arguments (#1720) |

## Roadmap

- Resource tools for exploring solutions and components
- Write operations (with confirmation prompts)
- Streaming responses for large result sets
- WebSocket transport for multi-client scenarios
