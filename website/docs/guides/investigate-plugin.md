---
title: Investigate a plug-in failure
description: Find a failed Dataverse operation and identify the plug-in that ran.
---

Start with the environment, approximate time, and operation that failed. If the error included a correlation ID, keep it with your notes.

## Find the trace

In PPDS for VS Code, select the affected environment and open **Plugin Traces**. Choose **Exceptions**, then select a trace near the failure time. The **Exception** tab shows the message, the stack trace, and the last lines the plug-in logged. Compare the message, plug-in type, and exception with the operation you saw. **Step** opens the registered step that ran, and **Whole operation** lists every trace with the same correlation ID.

A trace can appear half a minute after the plug-in ran, so refresh if yours isn't there yet.

From the terminal, use your own environment URL and widen the time window if needed.

```bash
ppds plugin-traces list --errors-only --last-hour --environment https://yourorg.crm.dynamics.com
```

## Check what failed

Read the exception and trace messages in execution order. Other steps can run for the same request. Use the correlation ID to find related entries before attributing the failure to one step. Record the environment, trace ID, and plug-in type so another developer can repeat the investigation.

An empty list can mean the time window missed the event, tracing did not capture it, or your account cannot see the records. Check those conditions before reproducing an operation that changes data.

[Trace filters and options](../reference/cli/plugin-traces/list.md)
