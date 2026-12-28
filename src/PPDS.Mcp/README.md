# PPDS.Mcp

MCP server exposing Power Platform capabilities for AI assistant integration.

## Installation

```bash
dotnet tool install -g PPDS.Mcp
```

## Quick Start - Claude Code

Add the following to `.mcp.json` in your project, or to `~/.claude.json` to have the server in every project:

```json
{
  "mcpServers": {
    "ppds": {
      "command": "ppds-mcp-server",
      "args": []
    }
  }
}
```

Once configured, Claude Code can query your Dataverse environment using natural language. The MCP server reads authentication from your PPDS profile (see [Authentication](#authentication) below).

The server only reads: no tool changes Dataverse, and `ppds_query_sql` runs only a SELECT. An agent
that writes uses the [PPDS CLI](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/src/PPDS.Cli/README.md).
Tools that 1.x had and what to use instead are in the
[upgrade guide](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/website/docs/guides/upgrade-to-2.0.md#removed-mcp-tools).

## Quick Start - Other MCP Clients

PPDS.Mcp uses stdio transport. Launch the server and communicate over stdin/stdout:

```bash
ppds-mcp-server
```

Any MCP-compatible client can connect by spawning the process and exchanging JSON-RPC messages over stdio.

The server captures the profile and environment at startup. Use `--profile <name>`
and `--environment <url>` to select them explicitly. Global profile changes do
not redirect an existing server. Switching is disabled unless a destination is
listed with `--allowed-env <url>`; permitted switches affect future calls in this
session only. Calls already running retain their captured target.

The server also accepts `--log-level <level>`, `--version`, `--help` and `--read-only`, which changes nothing:
it is there for configurations written for 1.x. These are the only arguments it accepts, spelled
exactly; any other argument, such as `--readonly`, stops the server at start-up with a message on
stderr and exit code 3.

Every tool takes only the arguments in its schema, spelled exactly and each given once. A call
with another name, or the same name twice, is refused with `Validation.InvalidValue` and
nothing runs.

### Warnings about your version

At most once a day, when it starts, the server asks nuget.org whether the version you have has a warning there: a
deprecation or a known vulnerability. It writes such a warning to stderr, which most clients keep in a log. From the next start
on, the instructions that it gives your agent also have it, and ask the agent to tell you once. Nothing is blocked, and the
server does not wait for the check. To update, close the MCP client, run the command from the warning, and start the client again.

## Available Tools

### Authentication & Environment

| Tool | Description |
|------|-------------|
| `ppds_auth_who` | Get the current authentication profile context including identity, connected environment, and token status. |
| `ppds_env_list` | List available Dataverse environments accessible with the current profile. Supports filtering by name, URL, or ID. |
| `ppds_env_select` | Select an allowed environment for subsequent calls in this session without changing global defaults. |

### Querying

| Tool | Description |
|------|-------------|
| `ppds_query_sql` | Run one read-only SQL SELECT, which Dataverse executes itself. Supports JOINs, subqueries, UNION, GROUP BY, window functions, TOP and OFFSET/FETCH. |
| `ppds_query_fetch` | Execute a raw FetchXML query against Dataverse. Use for advanced query features not available in SQL. |

### Data & Schema Exploration

| Tool | Description |
|------|-------------|
| `ppds_data_schema` | Get the schema (fields/attributes) for a Dataverse entity including types, constraints, and option set values. |
| `ppds_metadata_entities` | List tables, with filters by name and by custom tables. |
| `ppds_metadata_entity` | Get detailed entity metadata including attributes, relationships, keys, and ownership type. |

### Plugin Analysis

| Tool | Description |
|------|-------------|
| `ppds_plugins_list` | List registered plugin assemblies with their types and step registrations. Supports filtering by assembly name. |
| `ppds_plugins_get` | Get one assembly, package, plug-in type, step or image by name or ID. |
| `ppds_plugin_traces_list` | List plugin trace logs with filtering by entity, message, type name, or errors only. |
| `ppds_plugin_traces_get` | Get full details of a specific plugin trace including message block (trace output) and exception details. |
| `ppds_plugin_traces_timeline` | Build a hierarchical execution timeline for a transaction using correlation ID. Shows how plugins chain together and identifies performance bottlenecks. |

### Solutions

| Tool | Description |
|------|-------------|
| `ppds_solutions_list` | List the solutions in the environment. |
| `ppds_solutions_components` | List the components of a solution. |

## Authentication

PPDS.Mcp reads authentication from your PPDS profile store. Create a profile before using the MCP server:

```bash
# Interactive browser login (recommended for development)
ppds auth create

# Device code flow (for remote/headless scenarios)
ppds auth create --deviceCode

# Service principal (for CI/CD and automation)
ppds auth create --name ci \
  --applicationId <id> \
  --clientSecret "$DATAVERSE_CLIENT_SECRET" \
  --tenant <tid> \
  --environment https://org.crm.dynamics.com
```

> **Note:** Avoid hardcoding the client secret in scripts or passing a literal value on the command line, where it can leak into shell history, CI logs, or process listings. Supply it from your CI/CD system's secret store via an environment variable, as shown above.

After creating a profile and selecting an environment, the MCP server automatically uses those credentials for all Dataverse operations.

## Target Frameworks

- `net8.0`
- `net9.0`
- `net10.0`

## License

MIT License

## Troubleshooting & Support

### Report a Bug

Found an issue? Please report it on GitHub:
[Report an Issue](https://github.com/joshsmithxrm/power-platform-developer-suite/issues)

Include:
- PPDS MCP server version: `ppds-mcp-server --version`
- Error message or unexpected behavior
- Steps to reproduce
- Your OS and .NET runtime version (`dotnet --info`)
