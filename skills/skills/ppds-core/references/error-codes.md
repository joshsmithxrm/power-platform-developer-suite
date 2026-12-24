# PPDS error interpretation — exit codes and error codes

Source of truth: PPDS CLI 2.0 (`ExitCodes.cs`, `ErrorCodes.cs` in the
public repository). With `--output-format Json`, a result and an error
are the same envelope on **stdout**; progress and logs go to stderr. Without it,
an error is a text on stderr:

```json
{
  "version": "2.0",
  "success": false,
  "error": {
    "code": "Auth.ProfileNotFound",
    "message": "Profile 'production' not found.",
    "target": "production"
  },
  "timestamp": "2026-01-03T12:00:00Z"
}
```

A failure can also have `data`, with what was done until then or the records it
is about: read both. Two cases have no envelope, also with
`--output-format Json`:

- A command line that PPDS cannot read, such as one with an unknown or a missing
  option, exits 3 with text on stderr. stdout is empty or has the help text.
- `ppds api request` writes the answer of Dataverse as it came. An answer with
  another status than 2xx goes to stderr, with exit code 1. Without an answer,
  the error is an envelope.

The JSON lines on stderr of `ppds data schema`, `export`, `import` and `copy` are
progress. Their result is the envelope on stdout.

## Before you repeat a command that writes

A command that failed can have changed something first. The advice below to retry
is for commands that only read. After a failed write, look at what was done, tell
the user, and repeat only what is missing:

- **`ppds data` commands:** read the counts in `data`: what was written or
  deleted, what failed, what got no answer (`unconfirmedCount`, or
  `recordsUnconfirmed` of `import` and `copy`) and what was not tried
  (`notAttemptedCount`, `recordsNotAttempted`). `import` and `copy` write some lookups
  afterwards and count those apart (`deferredUpdatesUnconfirmed`,
  `deferredUpdatesNotAttempted`). `errorsOmitted` counts the errors
  that are not listed. Without counts, look at the environment. This also holds
  after a lost connection or sign-in (exit code 4 or 5) and after a cancelled run
  (exit code 2). `ppds data load` without `--key` creates every row, so running the
  whole file again makes duplicates of the rows that are already there.
- **`ppds plugins deploy`:** exit code 2 or 12 without an `error` in the envelope
  means that an assembly failed, and a part of it can be registered. With 12,
  Dataverse did not confirm a write (`Operation.WriteNotConfirmed`), so it may have
  been made, or the check after the deployment could not be completed. An `error`
  next to 12 can be about a later part of the file, such as a Custom API. `data[].error`
  has the reason and `data[].errorCode` the code. `data[].outcomes` lists each write as
  `acknowledged` or `unknown`. Run `ppds plugins diff` before you deploy again.
- **`ppds api request`:** a POST, PATCH, PUT or DELETE that was answered with status
  408 or 5xx, such as 504, may have been carried out, although the exit code is 1.
  Look at the environment before you send it again.
- **Any other command:** look at the environment.

## Process exit codes

| Exit code | Meaning | What an agent should do |
|-----------|---------|------------------------|
| 0 | Success | Continue. |
| 1 | Partial success — some records failed (a data command may have stopped at the first one), `ppds data schema` left out a table, or a comparison (`ppds plugins diff`, `ppds schema compare`) found differences | Inspect the failures or differences in the output; report the "X of Y" counts to the user; do not silently retry the whole batch. |
| 2 | Failure — operation could not complete | Read the error envelope; act on the `error.code` per the table below. `ppds plugins deploy` and a cancelled `ppds data load`, `update` or `delete` can exit 2 without an `error`. They and a cancelled `import`, `copy` or `truncate` can have done a part: see the section above. |
| 3 | Invalid arguments | Nothing was written. Re-check the flags against the command's `--help` — one was probably hallucinated, mistyped or empty — or an input file was refused; the message says which. |
| 4 | Connection error — not reached, no answer in time, or throttled | Verify environment URL (`ppds env who`); check network. Retry a command that only reads once. A command that writes can have done a part: see the section above. |
| 5 | Authentication failed | Run `ppds auth who`; re-authenticate (`ppds auth create` / `ppds auth select`); for service principals check secret/cert expiry. A sign-in can also end during a write: see the section above. |
| 6 | Not found (profile, environment, file, table, record) | Verify the name with the matching `list` command before retrying. |
| 7 | Mapping required — auto-mapping incomplete | `ppds data load`: some CSV columns match no column of the table. Generate a mapping (`--generate-mapping`) and complete it, or leave those columns out with `--skip-unmapped` if the user agrees. |
| 8 | The input was read and did not pass a check — a mapping file, a filter that matches nothing, more records than `--max-affected`, errors in a deployment settings file — or `ppds schema compare` found a difference of severity Error | Correct what the message names; do not force past it blindly. |
| 9 | Forbidden — a managed component or a missing privilege | Stop. Explain to the user why the platform refuses; do not look for bypasses. |
| 10 | Precondition failed — what is there now is in the way: dependents, a name in use, a draft or record that changed meanwhile | Resolve what the message names first; never overwrite it unseen. |
| 11 | Confirmation required — the command needs a yes and nobody can answer | Nothing was written. `Environment.ConfirmationRequired` is about the environment (`--confirm-env <url>`), `Operation.ConfirmationRequired` about the change itself (`--force`); a command can need both. Show the user the pending change, and add the option only after they agree. |
| 12 | Incomplete — the result is unknown: a check could not be completed, or a write was not confirmed | Do not read it as success, "no differences" or "safe". Tell the user what the message says is unknown. After a write, check the target environment first, and do not retry before you know whether it happened. |

## Error codes by category (`error.code`)

The error code decides the exit code, with one exception: `ppds plugins deploy`, and a
`ppds data load`, `update` or `delete` that was stopped, exit 12 with any
`error.code` if a write got no answer. So test the exit code there. A
command that ran and reports on its result, such as a comparison, a deployment or
a data command with failed records, can exit 1, 2, 8, 10 or 12 without an
`error.code`: then read `data`.

Codes are `Category.Name` strings. The most actionable ones:

### Auth / Profile / Connection

| Code | Meaning / agent action |
|------|------------------------|
| `Profile.NotFound`, `Auth.ProfileNotFound` | Named profile missing — `ppds auth list` to see what exists. |
| `Profile.NoActiveProfile`, `Auth.NoActiveProfile` | No active profile — `ppds auth select --name <n>` or create one. |
| `Auth.Expired` | Token expired or refused — interactive methods may need re-login. If the command writes, look at what it had done first. |
| `Auth.InvalidCredentials` | Bad secret/cert/password — confirm with the user; never guess credentials. |
| `Auth.WrongAccount` | The sign-in used another account than the profile's — ask the user to sign in with the profile's own account. |
| `Auth.SignInTimedOut` | Nobody finished the sign-in within 5 minutes — ask the user to be ready, then run the command again. |
| `Auth.InteractiveSignInBlocked` | A sign-in is needed and prompting is turned off — the user has to sign in themselves. |
| `Auth.InsufficientPermissions` | The identity lacks Dataverse privileges — needs admin action, not a retry. |
| `Auth.CertificateError` | Certificate file missing or invalid. |
| `Connection.Throttled` | Dataverse service-protection 429 — back off and retry later (a write: only what is missing); reduce parallelism; do not hammer. |
| `Connection.Timeout`, `Connection.Failed` | Transient or network, or a wrong address. If the message says "Check the address", or that nothing was changed, updated, deleted or written, the command stopped before it wrote anything: compare the address with the one the user gave, and do not add `--confirm-env` for this. Otherwise one retry is reasonable for a command that only reads. Never simply repeat a write: a part of it can be done, see [Before you repeat a command that writes](#before-you-repeat-a-command-that-writes). |
| `Connection.EnvironmentNotFound` | Environment name/URL didn't resolve — `ppds env list --filter <text>`. |
| `Connection.AmbiguousEnvironment` | The name matches several environments — use the full URL. |

### Query

| Code | Meaning / agent action |
|------|------------------------|
| `Query.ParseError` | The SQL has a syntax error — fix the statement (`LIMIT` is not T-SQL; use `TOP`). |
| `Query.TdsIncompatible` | PPDS refused the SQL because it is not one read-only SELECT; nothing was run. The message names the part — rewrite it, or use `ppds data` to change records. |
| `Query.TdsConnectionFailed` | The SQL endpoint is off for the environment, or the account lacks the privilege — tell the user what the message says an administrator must do; `ppds query fetch` works without it. |
| `Query.ExecutionFailed` | Dataverse refused the query — the message carries its reason, such as a column that does not exist, or `WITH`. |
| `Query.InvalidFetchXml` | The text is not valid FetchXML — fix it. |
| `Query.ResultIncomplete` | A CSV would have been cut at the row limit; no rows were written — SQL: raise `--top`. FetchXML: read page by page with `--page`; a `--top` above 5,000 does not help. |

### Operations and components

| Code | Meaning / agent action |
|------|------------------------|
| `Operation.PartialFailure` | Batch partially failed — report exact counts; never claim full success. From `ppds data schema`: the schema was written without the tables in `data.entitiesNotRead`, each with the reason — tell the user before you export with it. |
| `Operation.Internal` | A defect in PPDS, not a mistake in the command — report the message to the user; do not vary the command until it works. |
| `Operation.FileAccessFailed` | A file could not be read or written — no permission, in use, or no space. |
| `Operation.Timeout` | `ppds import-jobs wait` stopped waiting; the import can still be running — wait again, do not import again. |
| `Operation.WriteNotConfirmed` | A change was sent and Dataverse did not answer, so it may have been made — look at the environment before you send it again. |
| `Operation.InProgress` | Conflicting operation already running — wait, don't double-submit. |
| `Operation.ConfirmationRequired` | The command asks first and nobody can answer (redirected input); nothing was changed — show the user what it would do, and add `--force` only after they agree. |
| `Operation.NotFound` | The named record or solution does not exist in this environment; nothing was changed — check the name and the environment. |
| `Operation.Duplicate` | The name is taken, or matches several records; nothing was written. The message says which records — update the right one instead. |
| `Environment.ConfirmationRequired` | The environment is protected; nothing was written — show the user the change and the URL in the message, and add `--confirm-env <url>` only after they agree. |
| `Environment.ConfirmationTargetMismatch` | `--confirm-env` names another environment than the command would write to; nothing was written — find out which one the user means before you correct either address. |
| `Environment.ProtectionLoweringConfirmationRequired` | `ppds env config --type` or `--remove` could make writes to this environment run without confirmation; nothing was saved or removed — that is the user's decision, never a step on the way to a write. |
| `Operation.SelectionChanged` | The records of a `data update` or `data delete` changed after the preview; nothing was written — preview again and show the user the new preview, never retry with `--force`. |
| `Data.NoRecords`, `Data.LimitExceeded` | The file or filter gives no records, or more than `--max-affected`; nothing was written — check the selection, and raise the limit only if the user expects that many. |
| `Data.MappingIncomplete`, `Data.MappingInvalid` | `ppds data load` could not match every column, or refused the mapping file; nothing was written — see exit codes 7 and 8. |
| `Data.RowRefused` | In the list of errors of `ppds data load`, `update`, `delete`, `import`, `copy` or `truncate`: Dataverse refused this record; the message gives its reason. The `--error-report` file of `ppds data import` has Dataverse's own number instead. |
| `Data.WriteUnconfirmed` | Dataverse did not answer for this record, so it may have been written or deleted — look at the record before you send it again. Also the `error.code` of `ppds data import`, `copy` and `truncate` when that happened to any record or lookup; after a cancel the code is `Operation.Cancelled`, and only the counts say it. |
| `Plugin.HasChildren` | Unregistering something with children (the message lists them) — remove them first, or add `--cascade` if the user agrees that they go too. |
| `Plugin.HasHiddenSteps` | A Custom API uses the plug-in type — unregister the Custom API the message names; `--cascade` does not help. |
| `Plugin.InUse` | Something else, such as a data provider or a workflow, uses the plug-in type; nothing was deleted — remove or change what the message names first; `--cascade` does not help. |
| `Plugin.VerificationFailed`, `View.VerificationFailed`, `Forms.RepairNotVerified`, `Forms.RepairWriteOutcomeUnknown` | The change was sent, and it could not be seen whether it is stored — look at the step, view or form before you try again. |
| `Solution.ImportFailed` | The import failed — `ppds import-jobs get <id>` with `--environment <target-url>` gives the reason. |
| `Solution.ImportUnconfirmed` | It is not known whether the import ran — look with `ppds import-jobs list --environment <target-url>` before you import again. |
| `WebResource.Conflict` | Server copy changed since pull — pull into a second folder, put the edits into the files there, and push that folder. |
| `View.StaleDraft`, `Forms.StaleDraft`, `ModelDrivenApp.StaleDraft` | Someone else saved it after PPDS read it; nothing was written — look at the new draft, then run the command again. |
| `View.ManagedComponentNotEditable` | Dataverse refused the edit of a managed view — make it in the source (unmanaged) environment. |
| `External.DataverseRefused`, `External.MissingPrivilege` | Dataverse refused the request; the message gives its reason or the missing privilege — correct the request, or have an administrator grant the privilege. |
| `MetadataAuthoring.WriteNotConfirmed`, `MetadataAuthoring.PublishNotCompleted` | A table, column, choice or other metadata change was sent; it could not be confirmed, or it is saved but not published — do what the message says, and do not send the change again before you have looked. |
| `MetadataAuthoring.DependencyConflict` | Other components depend on what would be deleted; nothing was deleted — show the user the list. |
| `MetadataAuthoring.DependencyCheckIncomplete` | The dependencies could not all be read — do not call the delete safe. |
| `Validation.SchemaInvalid` | A file is not valid JSON or XML, or not in the expected format — correct the file. |
| `Flow.OutcomeUnknown`, `Flow.VerificationTimeout` | The new state of the flow could not be seen — look at it with `ppds flows get` before you try again. |
| `Safety.ShakedownActive` | A PPDS safety session has mutations locked — do not work around it. |

Other categories: `Validation.*`, `Api.*`, `PluginTrace.*`, `UpdateCheck.*`,
`ServiceEndpoint.*`, `CustomApi.*`, `DataProvider.*`, `DataSource.*`, and more
codes in those above.
When you hit an unfamiliar code, trust the `message` field —
it is written to be actionable — and report it verbatim to the user.
