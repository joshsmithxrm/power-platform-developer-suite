# Changing tables, columns and choices

Why PPDS changes Dataverse metadata the way it does. The code is in
[`Services/Metadata/Authoring`](../../src/PPDS.Cli/Services/Metadata/Authoring). The commands are
described in [Editing metadata](../METADATA-EDITING.md).

## Reading and writing are separate services

`IMetadataQueryService` reads and may answer from a cache. `IMetadataAuthoringService` writes, and it
checks its input, needs a solution and clears the cache. Code that only reads cannot change a schema by
mistake. The CLI, the daemon and the MCP server all use the same authoring service, so a rule added
there applies to all of them.

## Say which solution

Creating, updating or deleting a table, column, relationship, key or global choice needs `--solution`.
There is no default and PPDS does not guess. Without one, Dataverse would put new parts in the Default
Solution, which is a common mistake and tedious to undo.

Options of a local choice and status reasons are the exception. There the solution is optional, and
supplies the publisher's number prefix when you don't give a value yourself.

A solution does not limit a delete. Deleting a table removes it from the environment, not from the
solution.

## Publishing is a choice

A change is not published unless the caller asks with `--publish`. Several changes can then be
published together, and nobody publishes someone else's unfinished work by surprise.

## Check what was stored

Dataverse can accept a change and not store it. This was seen with labels, when the language of the
text differs from the base language of the organisation, and with cascade settings on relationships.

So after a write that sends a label, or creates a relationship with cascade settings, PPDS reads the
result back and compares it. If it differs, or can't be read, the error is `WRITE_NOT_CONFIRMED`. The
message says what was written, what is stored and that nothing was published. The code is in
[`WriteConfirmation.cs`](../../src/PPDS.Cli/Services/Metadata/Authoring/DataverseMetadataAuthoringService.WriteConfirmation.cs).

This error does not mean that nothing happened. The change may be there, so look before running the
command again.

## When a change is interrupted

Dataverse finishes a request it has received, even when the caller stops waiting. So once a write is
sent, a cancellation, a timeout or a lost connection means that the outcome is unknown. PPDS says so,
says what to check, and never sends the write again by itself. After a cancellation it waits less than
a second for the answer, because the command line ends two seconds after Ctrl+C.

A publish that fails or is cancelled after a write never hides that the change is saved. All of this is
in [`WriteOutcome.cs`](../../src/PPDS.Cli/Services/Metadata/Authoring/DataverseMetadataAuthoringService.WriteOutcome.cs).

## Deleting

A deleted table takes its data with it. For tables, columns, relationships, keys and global choices,
four things stand in the way:

1. **Dependencies.** PPDS asks Dataverse what depends on the part and refuses if anything does. If the
   answer is incomplete, it refuses too. The service checks this itself, so no caller can leave it out.
2. **Typed confirmation.** The command line asks for the exact words, such as `DELETE TABLE account`.
   `--force` skips the question, not the dependency check.
3. **No silent yes.** Without a terminal and without `--force`, the command stops with
   `CONFIRMATION_REQUIRED`.
4. **`--dry-run`** shows what would happen and never writes.

Removing a single option or status reason asks for confirmation too, but has no dependency check.

**The MCP server cannot delete metadata.** An assistant that deletes the wrong table does damage that
is hard to repair, and typed confirmation means little when the assistant does the typing. Its tools
create and update. For a delete, the assistant can give the person the command to run.

## Names of the commands

The nouns follow the SDK: `entity`, `attribute`, `optionset`, `relationship`, `key`. The words from the
maker portal (`table`, `column`, `choice`) still work but are deprecated. One name for each thing keeps
help, scripts and code in step.

The verb comes before the name: `ppds metadata entity update account`. System.CommandLine reads a
subcommand before the argument of its parent, so `entity account update` cannot work without a parser
of our own. The `entity` verbs take the table as an argument or as `--entity`. If both are given they
must agree.

## Choices

**A local choice must say that it is local.** The SDK does not set `IsGlobal` for a choice defined
inside a column, and Dataverse then rejects the column. The code sets `IsGlobal = false` itself.

**One place picks option values.** [`OptionValueDeriver`](../../src/PPDS.Dataverse/Metadata/Authoring/OptionValueDeriver.cs)
is used for status reasons and for options of a local choice. A value you give is used, and refused if
it is taken. Otherwise the first free value from the publisher's prefix times 10,000 is used. A second
copy of this rule would sooner or later give different numbers.

## When you change this code

- Put a rule in the service, not in a command, so that every caller gets it.
- If Dataverse might ignore part of a write, read it back.
- After a write, report failures as "written, not confirmed", never as if nothing happened.
- Don't add a delete to the MCP server.
