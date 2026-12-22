# PPDS error interpretation — exit codes and error codes

Source of truth: PPDS CLI 1.4.2 (`ExitCodes.cs`, `ErrorCodes.cs` in the
public repository). Errors are emitted to **stderr** as a structured JSON
envelope; **stdout carries only data**:

```json
{
  "version": "1.0",
  "success": false,
  "error": {
    "code": "Auth.ProfileNotFound",
    "message": "Profile 'production' not found.",
    "target": "production"
  },
  "timestamp": "2026-01-03T12:00:00Z"
}
```

## Process exit codes

| Exit code | Meaning | What an agent should do |
|-----------|---------|------------------------|
| 0 | Success | Continue. |
| 1 | Partial success — some records failed; a data command may have stopped at the first one | Inspect per-record failures on stderr/output; report the "X of Y" counts to the user; do not silently retry the whole batch. |
| 2 | Failure — operation could not complete | Read the stderr error envelope; act on the `error.code` per the table below. |
| 3 | Invalid arguments | Re-check flags against this skill's `references/cli-*.md` tables — a flag was probably hallucinated or mistyped. |
| 4 | Connection error | Verify environment URL (`ppds env who`); check network; retry once. |
| 5 | Authentication failed | Run `ppds auth who`; re-authenticate (`ppds auth create` / `ppds auth select`); for service principals check secret/cert expiry. |
| 6 | Not found (profile, environment, file) | Verify the name with the matching `list` command before retrying. |
| 7 | Mapping required — auto-mapping incomplete | Data import path: generate a mapping (`--generate-mapping`) or pass `--force` knowingly. |
| 8 | Validation error — for example an incomplete mapping | Fix the input file/schema; do not force past it blindly. |
| 9 | Forbidden — action not allowed (e.g. deleting a managed component) | Stop. Explain to the user why the platform refuses; do not look for bypasses. |
| 10 | Precondition failed — blocked by current state (e.g. has children) | Resolve the dependency first (the message names it). |
| 11 | Confirmation required — interactive prompt needed but stdin redirected | A safety prompt fired in a non-interactive context. Surface the pending action to the human; only rerun with the documented confirm/force flag after explicit approval. |
| 12 | Incomplete — the result is unknown: a check could not be completed, or a data write got no answer | Check the target environment first. Do not treat it as success, and do not retry a write before you know whether it happened. |

## Error codes by category (`error.code` on stderr)

Codes are `Category.Name` strings. The most actionable ones:

### Auth / Profile / Connection

| Code | Meaning / agent action |
|------|------------------------|
| `Profile.NotFound`, `Auth.ProfileNotFound` | Named profile missing — `ppds auth list` to see what exists. |
| `Profile.NoActiveProfile`, `Auth.NoActiveProfile` | No active profile — `ppds auth select --name <n>` or create one. |
| `Auth.Expired` | Token expired — interactive methods may need re-login. |
| `Auth.InvalidCredentials` | Bad secret/cert/password — confirm with the user; never guess credentials. |
| `Auth.InsufficientPermissions` | The identity lacks Dataverse privileges — needs admin action, not a retry. |
| `Auth.CertificateError` | Certificate file missing or invalid. |
| `Connection.Throttled` | Dataverse service-protection 429 — back off and retry later; reduce parallelism; do not hammer. |
| `Connection.Timeout`, `Connection.Failed` | Transient or network — one retry is reasonable. |
| `Connection.EnvironmentNotFound` | Environment name/URL didn't resolve — `ppds env list --filter <text>`. |
| `Connection.AmbiguousEnvironment` | Partial name matched several environments — use the URL or unique name. |

### Query

| Code | Meaning / agent action |
|------|------------------------|
| `Query.ParseError` | SQL didn't parse — check the dialect notes in the ppds-query skill. |
| `Query.DmlBlocked` | Safety guard blocked the DML (e.g. UPDATE/DELETE without WHERE, cross-env policy). Read the message; fix the statement — do not blindly add bypass flags. |
| `Query.DmlConfirmationRequired` | DML needs confirmation — show the human the statement + target environment; rerun with `--confirm` only after approval. |
| `Query.DmlRowCapExceeded` | Would affect more rows than the cap (default 10,000) — confirm intent with the human before `--no-limit`. |
| `Query.AggregateLimitExceeded` | FetchXML 50K aggregate limit hit — the engine usually partitions automatically; simplify or partition the query. |
| `Query.TdsIncompatible` | Query can't run on the TDS endpoint — drop `--tds` and let it transpile to FetchXML. |
| `Query.TdsConnectionFailed` | TDS endpoint unreachable/disabled in the org — fall back to FetchXML path. |
| `Query.SubqueryMultipleRows` | Scalar subquery returned >1 row — fix the SQL. |
| `Query.ResultIncomplete` | A CSV would have been cut at the row limit; no rows were written — SQL: raise `--top`. FetchXML: read page by page with `--page`; a `--top` above 5,000 does not help. |

### Operations and components

| Code | Meaning / agent action |
|------|------------------------|
| `Operation.PartialFailure` | Batch partially failed — report exact counts; never claim full success. |
| `Operation.InProgress` | Conflicting operation already running — wait, don't double-submit. |
| `Operation.ConfirmationRequired` | The command asks first and nobody can answer (redirected input); nothing was changed — show the user what it would do, and add `--force` only after they agree. |
| `Operation.SelectionChanged` | The records of a `data update` or `data delete` changed after the preview; nothing was written — preview again and show the user the new preview, never retry with `--force`. |
| `Plugin.HasChildren` | Unregistering something with children — remove children first (message lists them). |
| `Plugin.HasHiddenSteps` | A Custom API uses the plug-in type — unregister the Custom API the message names; `--force` does not help. |
| `Plugin.InUse` | Something else, such as a data provider or a workflow, uses the plug-in type; nothing was deleted — remove or change what the message names first; `--force` does not help. |
| `Solution.ImportFailed` | Check `ppds importjobs list` / `ppds importjobs get` for the job detail. |
| `WebResource.Conflict` | Server copy changed since pull — re-pull, merge, then push. |
| `View.ManagedComponentNotEditable` | Managed component — edits belong in the source (unmanaged) environment. |
| `Safety.ShakedownActive` | A PPDS safety session has mutations locked — do not work around it. |

Full category list also includes: `Validation.*`, `External.*`,
`PluginTrace.*`, `UpdateCheck.*`, `ServiceEndpoint.*`, `CustomApi.*`,
`DataProvider.*`, `DataSource.*`, `MetadataAuthoring.*`, `View.*`,
`WebResource.*`. When you hit an unfamiliar code, trust the `message` field —
it is written to be actionable — and report it verbatim to the user.
