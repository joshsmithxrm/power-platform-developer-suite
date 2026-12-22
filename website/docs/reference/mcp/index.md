---
sidebar_position: 1
title: MCP Server
description: Model Context Protocol server for AI assistant integration
---

# MCP Server

The [Model Context Protocol](https://modelcontextprotocol.io) is an open standard that lets AI assistants call external tools through a uniform JSON-RPC interface. `PPDS.Mcp` is a stdio-based MCP server that exposes Power Platform and Dataverse operations as MCP tools, so assistants like Claude Code and Cursor can query metadata, run FetchXML or SQL, and inspect plugin traces in your environments using the same authentication and services as the PPDS CLI.

:::warning[Plug-in trace deletion in PPDS.Mcp 1.x]

In PPDS.Mcp 1.2.2 and earlier, `ppds_plugin_traces_delete` can delete more plug-in traces than the call asks for, in some cases every trace in the environment. Start the server with `--read-only`, or turn the tool off in your MCP client. Read the [notice](../releases/trace-deletion-1x.md).

:::

## Installation

Install the server as a global .NET tool:

```bash
dotnet tool install --global PPDS.Mcp
```

This installs the `ppds-mcp-server` executable on your `PATH`. The server uses stdio transport, so you invoke it by pointing an MCP client at the executable rather than running it directly.

Verify the install:

```bash
ppds-mcp-server --help
```

## Configure Claude Code

Add an entry to your Claude Code MCP config (`.mcp.json` in the project, or the global `claude.json`):

```json
{
  "mcpServers": {
    "ppds": {
      "command": "ppds-mcp-server",
      "args": ["--profile", "my-profile"]
    }
  }
}
```

Restart Claude Code. The `ppds` server is now available, and all tool names will appear with the `ppds_` prefix (for example, `ppds_query_sql`, `ppds_metadata_entity`).

## Configure Cursor and other MCP clients

Cursor, Zed, Continue, and other MCP-compatible clients use the same server binary — only the config file location changes. Point the client at `ppds-mcp-server` with the same `args` array. See the [Cursor MCP docs](https://docs.cursor.com/context/model-context-protocol) or [Claude Code MCP docs](https://docs.claude.com/en/docs/claude-code/mcp) for client-specific config paths.

Any MCP client that supports stdio transport can host the server. The tool catalog is identical across clients.

## Session isolation flags

The server accepts command-line flags that scope what the AI can do within a session. Pass them via the `args` array in the client config.

| Flag | Description |
|------|-------------|
| `--profile <name>` | Pin the session to a named PPDS auth profile. Recommended for any production-adjacent use. If omitted, the server uses the active profile at the time of the first tool call. |
| `--environment <url>` | Pin the session to a specific environment URL. The assistant cannot switch away from this environment. |
| `--allowed-env <url>` | Add an environment URL to the allowlist for `ppds_env_select`. Repeatable. If you do not pass any `--allowed-env`, environment switching is disabled and the session is locked to the initial environment. |
| `--read-only` | In 1.x, refuse every tool that writes. 2.0 has no such tool, so there it is accepted and changes nothing. |

Flags are parsed at process start, so each MCP server entry in your client config represents one session configuration. To give the assistant one session on production and another on development, register two `mcpServers` entries with different names and flags.

Example: one session locked to production, one that can switch between development and test:

```json
{
  "mcpServers": {
    "ppds-prod": {
      "command": "ppds-mcp-server",
      "args": [
        "--profile", "prod",
        "--environment", "https://contoso.crm.dynamics.com",
        "--read-only"
      ]
    },
    "ppds-dev": {
      "command": "ppds-mcp-server",
      "args": [
        "--profile", "dev",
        "--allowed-env", "https://contoso-dev.crm.dynamics.com",
        "--allowed-env", "https://contoso-test.crm.dynamics.com"
      ]
    }
  }
}
```

## Available tool categories

The server has 15 tools, and all of them only read. For everything else, and for every change, an agent uses the [PPDS CLI](/docs/reference/cli).

| Category | Purpose | Tools |
|----------|---------|-------|
| Auth and environment | Identify the active profile, list and select environments | `ppds_auth_who`, `ppds_env_list`, `ppds_env_select` |
| Query | Run a SQL SELECT or FetchXML | `ppds_query_sql`, `ppds_query_fetch` |
| Metadata | Inspect tables, columns, relationships and keys | `ppds_metadata_entities`, `ppds_metadata_entity`, `ppds_data_schema` |
| Plugin registration | List and show assemblies, types, steps and images | `ppds_plugins_list`, `ppds_plugins_get` |
| Plugin traces | List and show traces, and build execution timelines | `ppds_plugin_traces_list`, `ppds_plugin_traces_get`, `ppds_plugin_traces_timeline` |
| Solutions | List solutions and their components | `ppds_solutions_list`, `ppds_solutions_components` |

This page describes PPDS 2.0, which is unreleased. PPDS.Mcp 1.2.2 has more tools, and some of them write: start it with `--read-only`. The [upgrade guide](../../guides/upgrade-to-2.0.md#removed-mcp-tools) lists the removed tools and what to use instead.

## Authentication

`PPDS.Mcp` reuses the same profile store as the CLI. Create a profile before connecting any MCP client:

```bash
ppds auth create
```

Then reference the profile by name with `--profile` in your MCP server config. Service principal, device code, and interactive browser auth are all supported; see the [authentication guide](/docs/guides/authentication) for details on creating profiles for different scenarios.

If you omit `--profile`, the server resolves to the active profile when the first tool is called. This is fine for single-profile developer machines but is discouraged for shared configs or CI, where the active profile is ambient state.

## Permissions and safety

No tool changes Dataverse, so a wrong tool call cannot either. An assistant can still read more than you meant, or read the wrong environment:

- **Constrain environments with `--environment` or `--allowed-env`.** Pin a production session to the production URL and omit any allowlist: the assistant cannot switch environments.
- **Give the profile only the rights it needs.** The tools read what the signed-in user may read.

Treat the MCP server the same way you treat an interactive CLI session: scope its auth, constrain its target, and read the tool calls before approving them.

## Next steps

- [Claude Code MCP docs](https://docs.claude.com/en/docs/claude-code/mcp) — host-side configuration and debugging
- [modelcontextprotocol.io](https://modelcontextprotocol.io) — protocol specification
- [PPDS CLI reference](/docs/reference/cli) — same backend, command-line surface
- [Authentication guide](/docs/guides/authentication) — create profiles for `--profile`
