# ppds-mcp-server — setup, tools and session flags

This describes PPDS 2.0. The server only reads: no tool changes records, metadata,
plug-ins or solutions. For changes, use the CLI.

| Tools | What for |
|-------|----------|
| `ppds_auth_who`, `ppds_env_list`, `ppds_env_select` | Who is signed in, which environments there are, and switching to an allowed one |
| `ppds_query_sql`, `ppds_query_fetch` | Records, with SQL or FetchXML |
| `ppds_metadata_entities`, `ppds_metadata_entity`, `ppds_data_schema` | Tables, columns, relationships and choices |
| `ppds_plugins_list`, `ppds_plugins_get` | Registered plug-ins |
| `ppds_plugin_traces_list`, `ppds_plugin_traces_get`, `ppds_plugin_traces_timeline` | Plug-in traces |
| `ppds_solutions_list`, `ppds_solutions_components` | Solutions and what is in them |

[mcp-tools.md](mcp-tools.md) has the description of each tool. If the host offers
a `ppds_` tool that is not in the table above, the server is older than 2.0, and some
of its tools write: do not write with it, and tell the user to update.

## Install

```bash
dotnet tool install -g PPDS.Mcp
ppds-mcp-server --help      # check: prints the arguments and does not start the server
```

The server binary is `ppds-mcp-server` (stdio transport, JSON-RPC). It reads
authentication from the same PPDS profile store as the CLI — create a profile
with `ppds auth create` first.

## Register with Claude Code

```json
{
  "mcpServers": {
    "ppds": {
      "command": "ppds-mcp-server",
      "args": ["--environment", "https://yourorg-dev.crm.dynamics.com"]
    }
  }
}
```

## Session flags

The user sets them in the MCP client's configuration. They apply to the whole
session, and no tool call can change them:

| Flag | Effect |
|------|--------|
| `--allowed-env <url>` | Allowlist for the `ppds_env_select` tool; repeat the flag for multiple environments. **If no `--allowed-env` is given, environment switching is disabled entirely** — the session stays locked to the startup environment. |
| `--profile <name>` | Lock the session to a named auth profile (default: active profile at first tool call). |
| `--environment <url>` | Lock the session to an environment URL (default: the profile's selected environment). |

```bash
# Stay in one environment
ppds-mcp-server --environment https://yourorg-dev.crm.dynamics.com

# Compare two environments: start in one, and allow switching to both
ppds-mcp-server --environment https://yourorg-dev.crm.dynamics.com \
  --allowed-env https://yourorg-dev.crm.dynamics.com \
  --allowed-env https://yourorg-test.crm.dynamics.com
```

`--read-only` is still accepted and changes nothing, because the server only reads.
Any other argument the server does not know, such as `--allow-writes`, stops it at
startup, and the reason is on stderr.

## Logging

Server logs go to **stderr** (stdout is reserved for the MCP protocol).
Verbosity: `--log-level <level>` or the `PPDS_MCP_LOG_LEVEL` environment
variable (default Warning).
