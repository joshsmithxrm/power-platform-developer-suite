---
title: "Notice: plug-in trace deletion in PPDS.Mcp 1.x"
description: The MCP trace delete tool in PPDS 1.x can delete more traces than the call asks for
sidebar_position: 2
---

# Notice: plug-in trace deletion in PPDS.Mcp 1.x

> **Fixed in 2.0.0.** Update PPDS.Mcp, PPDS CLI and PPDS for VS Code to 2.0.0 or later. Read the [upgrade guide](../../guides/upgrade-to-2.0.md) before you update. If you stay on 1.x, follow the steps below.

**If you use PPDS.Mcp 1.2.2 or earlier, start it with `--read-only`, or turn off `ppds_plugin_traces_delete` in your MCP client.** This tool can delete more plug-in traces than the call asks for, in some cases every trace in the environment. It does not ask for confirmation.

**Affected:** the MCP server, PPDS.Mcp 1.0.0-beta.2 through 1.2.2. There is no fixed 1.x version. The PPDS CLI and the VS Code extension can also delete other traces than you asked for: see [deleting by age](#deleting-by-age-in-the-cli-and-the-extension) and ["Delete selected"](#delete-selected-in-the-extension).

## What to do

1. Update to PPDS 2.0. Read the [upgrade guide](../../guides/upgrade-to-2.0.md) first.
2. Until then, start the server with `--read-only`, or turn the tool off in your MCP client. Type `--read-only` exactly: these versions ignore an option they do not know, and the server then stays able to write. You can also sign in as a user who cannot delete plug-in traces.
3. If an assistant has used this tool, do not take a missing trace as proof that a plug-in did not run.

## What is wrong

- **An empty filter is dropped.** A call whose only filter is an empty value, such as `typeName: ""`, deletes every plug-in trace in the environment. Next to another filter, the empty one is ignored: `typeName: ""` with `messageName: "Create"` deletes every Create trace.
- **`errorsOnly` also deletes the traces of successful runs.** Without another filter, it deletes every trace. With another filter, it deletes every trace that matches that filter.
- **A name filter matches any part of a name.** This applies to `typeName`, `messageName` and `primaryEntity`. For example, `primaryEntity: "account"` also deletes traces of `accountleads`.
- **An argument that the tool does not know is ignored.** A misspelled or unsupported filter is dropped without a message, so the call deletes more than it describes.
- **Deleting by age also takes newer traces from the same day.** `olderThanDays` compares only the date, so it can delete traces that are up to a day newer than asked.

An AI assistant chooses these values, so this can happen without you typing them.

## What can be lost

Only plug-in trace logs. PPDS cannot bring them back. Business data is not changed, nothing is disclosed, and nobody gains access. We know of no case where this happened to a user.

## Deleting by age in the CLI and the extension

The PPDS CLI and the VS Code extension do not delete traces by the filters above. Their delete by age has the same fault as `olderThanDays`:

- PPDS CLI 1.4.3 and earlier: `ppds plugin-traces delete --older-than`
- The VS Code extension 1.6.3 and earlier: "Delete older than..." in the Plugin Traces panel

With hours or minutes, such as `--older-than 30m`, the CLI can delete every trace from today, including the newest.

If you stay on 1.x, use whole days and add one. For example, to keep the traces of the last 7 days, delete those older than 8 days.

## "Delete selected" in the extension

In the VS Code extension 1.6.3 and earlier, "Delete selected" in the Plugin Traces panel can delete another trace than the one you see:

- **After you choose a trace in the Timeline tab.** The list highlights that trace and the details show it, but "Delete selected" deletes the trace whose row you clicked before.
- **After an error message has replaced the list.** The trace you clicked before is no longer on the page, but "Delete selected" still deletes it.

The question before the delete does not name the trace.

If you stay on 1.x, click the row of the trace in the list before you choose "Delete selected", and do not use it while the panel shows an error in place of the list. If a trace that you chose in the timeline has no row in the list, do not use "Delete selected" for it: it still deletes the trace you clicked before.

## Lists of failed traces are also wrong

The fault behind `errorsOnly` also affects lists. A list of failed traces shows every trace, and a list of successful traces is empty. The status shown for each trace is right. This applies to:

- PPDS CLI 1.4.3 and earlier: `ppds plugin-traces list` with `--errors-only` or `--success-only`
- The VS Code extension 1.6.3 and earlier: the Exceptions and Success Only filters and the Status condition in the Plugin Traces panel
- PPDS.Mcp 1.2.2 and earlier: `errorsOnly` in `ppds_plugin_traces_list`

## The fix

PPDS 2.0 fixes all of this. Its PPDS.Mcp only reads, so it has no tool that deletes, and it refuses an argument it does not know. In its CLI and VS Code extension, a delete by age takes only traces older than asked ([#1920](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1920)), and the lists of failed and successful traces are right ([#2364](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2364)). In the extension, "Delete selected" deletes the trace that is highlighted ([#2525](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/2525)).
