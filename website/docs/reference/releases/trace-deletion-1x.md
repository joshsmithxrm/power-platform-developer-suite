---
title: "Notice: plug-in trace deletion in PPDS.Mcp 1.x"
description: The MCP trace delete tool in PPDS 1.x can delete more traces than the call asks for
sidebar_position: 2
---

# Notice: plug-in trace deletion in PPDS.Mcp 1.x

**Affected:** the MCP server, PPDS.Mcp 1.0.0-beta.2 through 1.2.2. Version 1.2.2 is the current release. There is no fixed 1.x version.

## What is wrong

The MCP tool `ppds_plugin_traces_delete` can delete more plug-in trace logs than the call asks for. It does not ask for confirmation.

- **An empty filter deletes every trace.** A call whose only filter is an empty value, such as `typeName: ""`, deletes every plug-in trace in the environment. The same is true of `messageName` and `primaryEntity`.
- **`errorsOnly` also deletes the traces of successful runs.** Without another filter, it deletes every trace. With another filter, it deletes every trace that matches that filter.
- **An argument that the tool does not know is ignored.** A misspelled or unsupported filter is dropped without a message, so the call deletes more than it describes.

An AI assistant chooses these values, so this can happen without you typing them.

## What can be lost

Only plug-in trace logs. PPDS cannot bring them back. Business data is not changed, nothing is disclosed, and nobody gains access. We know of no case where this happened to a user.

The PPDS CLI and the VS Code extension cannot delete traces in this way.

## What to do

1. Start the server with `--read-only`, or turn off `ppds_plugin_traces_delete` in your MCP client. Type `--read-only` exactly: these versions ignore an option they do not know, and the server then stays able to write. You can also sign in as a user who cannot delete plug-in traces.
2. If an assistant has used this tool, do not take a missing trace as proof that a plug-in did not run.

## Lists of failed traces are also wrong

The fault behind `errorsOnly` also affects lists. A list of failed traces shows every trace, and a list of successful traces is empty. This applies to PPDS CLI 1.4.2 and earlier (`ppds plugin-traces list` with `--errors-only` or `--success-only`), the Exceptions and Success Only filters in the Plugin Traces panel of the VS Code extension 1.6.2 and earlier, and `errorsOnly` in the MCP tool `ppds_plugin_traces_list`. The status shown for each trace is right.

## The fix

The PPDS.Mcp version released with PPDS 2.0 refuses an empty filter and an argument it does not know. It is also read-only unless you start it with `--allow-writes`. The fix for `errorsOnly` and the lists is planned for PPDS 2.0 and tracked in [#2364](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2364). This notice will be updated when PPDS 2.0 is released.
