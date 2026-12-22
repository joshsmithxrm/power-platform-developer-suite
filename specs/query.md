# Query

**Status:** Implemented
**Last Updated:** 2026-12-22
**Surfaces:** CLI, Extension, MCP
**Code:** [src/PPDS.Cli/Services/Query/](../src/PPDS.Cli/Services/Query/), [src/PPDS.Dataverse/Query/](../src/PPDS.Dataverse/Query/), [src/PPDS.Cli/Services/History/](../src/PPDS.Cli/Services/History/), [src/PPDS.Cli/Commands/Serve/Handlers/](../src/PPDS.Cli/Commands/Serve/Handlers/), [src/PPDS.Extension/src/](../src/PPDS.Extension/src/)

---

## Overview

PPDS runs two kinds of query, and Dataverse executes both. SQL is one read-only `SELECT`, sent to the Dataverse SQL (TDS) endpoint. FetchXML is sent to the Dataverse API. PPDS translates neither into the other, evaluates nothing itself, and returns the rows and columns Dataverse returned.

Until 2.0, PPDS translated SQL to FetchXML and computed the rest itself, and ran SQL that writes. That engine returned wrong results for ordinary statements ([data-correctness notice](../website/docs/reference/releases/data-correctness-1x.md)). No command, panel or tool uses it any more; its code and [sql-values.md](./sql-values.md) are being removed (#2301).

### Goals

- **Dataverse's own answer**: what a query returns is what Dataverse returned for it
- **Reading only**: SQL never changes data
- **Query history**: track and recall queries per environment

### Non-Goals

- SQL that Dataverse does not run, such as `WITH`, or that writes
- One statement over two environments
- Converting SQL to FetchXML, and execution plans

---

## Architecture

The CLI, the daemon (VS Code) and the MCP server all run SQL through `ISqlQueryService` (Constitution A2) and FetchXML through `IQueryExecutor`.

```
SQL ───── ISqlQueryService ── NativeSqlStatement (one SELECT? add the row limit) ── ITdsQueryExecutor ── SQL (TDS) endpoint
FetchXML ───────────────────────────────────────────────────────────────────────── IQueryExecutor ───── Dataverse API
```

| Component | Responsibility |
|-----------|----------------|
| `SqlQueryService` | Checks the text, applies the row limit, runs it, and reports errors |
| `NativeSqlStatement` | Admits one read-only `SELECT` and writes the row limit into it |
| `TdsQueryExecutor` | Connects to the endpoint, reads the rows, and maps values and errors |
| `QueryExecutor` | Runs FetchXML through the connection pool, page by page, with formatted values |
| `QueryHistoryService` | Keeps query history per environment |

### Dependencies

- Depends on: [connection-pooling.md](./connection-pooling.md) for `IDataverseConnectionPool`
- Depends on: [per-panel-environment-scoping.md](./per-panel-environment-scoping.md) for the per-panel environment (Extension)
- Consumed by: [mcp.md](./mcp.md)

---

## Specification

### SQL

**What is accepted.** Exactly one `SELECT` without `INTO`. Refused before anything is sent, with `Query.TdsIncompatible`:
- any other statement, and more than one statement;
- `OPENQUERY`, `OPENROWSET`, `OPENDATASOURCE` and `NEXT VALUE FOR`, which can do more than read this environment;
- text the parser did not read to its end, and text longer than 200,000 characters.

Text that does not parse is refused with `Query.ParseError` and its position. Whether the endpoint supports the rest of a statement is Dataverse's answer, and is shown as Dataverse gave it (`Query.ExecutionFailed`). Joins, subqueries, `UNION`, `EXCEPT`, `GROUP BY`, window functions, `TOP`, `OFFSET … FETCH` and label columns such as `statecodename` worked in live checks; `WITH` did not.

**What is sent.** The text as typed, except for the row limit. A comment beginning `-- ppds:` is an ordinary comment.

**Row limit.** The CLI's `--top`, the MCP tool's `maxRows` and an export's limit always apply. The limit the extension sends, and the default of 5,000 when a caller gives none, give way to a statement's own `TOP` or `FETCH`. The limit is written into the statement, one row above it, so that `moreRecords` is known:
- `TOP`, or `OFFSET … FETCH` for a `UNION` or a `SELECT` in parentheses. Without an `ORDER BY`, a limited `UNION` is ordered by its first column;
- a larger plain number in the statement's own `TOP` or `FETCH` is lowered. `PERCENT`, `WITH TIES`, a limit that is not a plain number, and a limit inside parentheses that are ordered outside are left alone, and the rows are read up to the limit.

**No pages.** The endpoint has none. A result cut by the limit reports `moreRecords`, and every text, CSV and export route says so in words; to read further, raise the limit or use `ORDER BY` with `OFFSET` and `FETCH`. The total count is given only when every row was read.

**Stopping a query.** PPDS does not cancel a query to enforce a limit. After some queries were cancelled part-way, the endpoint refused or held the next connection for up to 29 seconds; after others it answered at once (#1799). When the user cancels, PPDS returns at once and asks the server to stop. Dataverse ends any query after five minutes.

**Results.** The rows and columns Dataverse returned. A repeated column name gets a number (`name`, `name_2`) and an unnamed column its position (`column1`), because a row is stored by column name.

### FetchXML

Sent as given, page by page, with formatted values, lookup names and a paging cookie. `ExecuteFetchXmlAllPagesAsync` reads every page unless the caller passes `maxRecords`, and holds the whole result in memory. When the cap stops the read while rows remain, the result has `MoreRecords = true` and `PageNumber` is the last page read. The read can be continued with `ExecuteFetchXmlAsync(fetchXml, PageNumber + 1, PagingCookie)` only when `PagingCookie` is not null (the cap fell on a page boundary and the server supplied a non-empty cookie). Otherwise run it again with a larger cap or none.

- A page that reports more rows but returns none, or that returns a non-empty cookie an earlier page returned, throws `QueryExecutionException` (`Query.ExecutionFailed`), even when the page reaches the cap.
- A query with `top` returns at most `top` rows: up to 5,000 it is sent once, as written and unpaged; above 5,000 it is read in pages of 5,000 and trimmed. Its result has `MoreRecords = false` only when it holds `top` rows or the server reports no more. On an elastic table, whose pages hold at most 500 rows, a `top` from 501 to 5,000 can return fewer rows with `MoreRecords = true`; use `maxRecords` there.
- For a query that names no columns, `Columns` holds the columns of every page.
- A `page` or `paging-cookie` already in a query that is read in pages is ignored.
- Rows can be missed or repeated between pages when the order is not unique or rows change during the read.
- The `QueryExecutionOptions` overloads (bypass plug-ins, bypass flows) apply to every page request and have no default implementation: an implementation applies the options or throws (#1736, #1741).

### Extension

- **Query mode**: the status text says "via TDS" for SQL and "via Dataverse" for FetchXML, from `queryMode` in the response.
- **Load More** is offered for FetchXML only, when Dataverse supplied a paging cookie.
- **Top N and DISTINCT** in the Data Explorer menu change the statement that is sent; when neither is switched on it is sent as typed.
- **Convert**: FetchXML can be converted to SQL. SQL cannot be converted to FetchXML.
- **Export** runs the query again. SQL and FetchXML both stop at 100,000 rows, and the completion message says when rows were left out (`moreRecords`).
- **Environment colors**: the toolbar has a 4px left border in the environment's configured color. Without one, the type decides (Production=Red, Sandbox=Brown, Development=Green, Test=Yellow, Trial=Cyan, Unknown=Gray).
- **DML confirmation**: the extension still sends `dmlSafety` and can still ask for a confirmation, but the daemon refuses every statement that writes and ignores the field. The flow is being removed (#2301).

### Query history

1. After a query succeeds, its text is normalized and stored
2. The same normalized text updates the existing entry
3. Entries are written atomically to `~/.ppds/history/{sha256(url)[:16]}.json`, at most 200 per environment
4. Entries can be read by ID or searched. A corrupt file is logged and replaced; a failure to write history never fails the query

---

## Core Types

```csharp
public interface ISqlQueryService
{
    Task<SqlQueryResult> ExecuteAsync(SqlQueryRequest request, CancellationToken cancellationToken = default);
}

public interface ITdsQueryExecutor
{
    Task<QueryResult> ExecuteSqlAsync(string sql, int? maxRows = null, CancellationToken cancellationToken = default);
}
```

`QueryResult` holds the columns, the records, the count, `MoreRecords` and, for FetchXML, the paging cookie and the executed FetchXML. `QueryValue` holds a raw value with its formatted text and, for a lookup, the target table and ID.

---

## Error Handling

| Error | Condition | Shown |
|-------|-----------|-------|
| `Query.ParseError` | The text is not valid SQL | Line, column, and the place in the editor |
| `Query.TdsIncompatible` | Not one read-only `SELECT` | What was found, and that nothing was run |
| `Query.TdsConnectionFailed` | The endpoint is switched off or unreachable, or the user lacks the privilege | The reason, what an administrator can change, and that FetchXML still works |
| `Query.ExecutionFailed` | Dataverse refused or stopped the query | The reason Dataverse gave |

---

## Design Decisions

### Why does Dataverse run the SQL?

**Context:** An audit of 436 `SELECT` statements against a live environment found many wrong results from PPDS's own engine, and errors in SQL that writes can damage data.

**Decision:** Remove the engine (#2301). Dataverse already runs SQL itself, read-only.

**Consequences:**
- Positive: the result is Dataverse's own; far less code
- Negative: no SQL that writes, no `WITH`, no statement over two environments, no SQL to FetchXML conversion, no plans; an administrator can switch the endpoint off

### Why is the row limit written into the statement?

**Context:** Reading a few rows of a large result and then stopping either reads the rest or cancels the query, and a cancelled query can hold up the next connection.

**Decision:** Let Dataverse apply the limit.

### Why per-environment history?

**Decision:** One file per environment, named by a hash of its URL, so that queries of different environments are never mixed.

---

## Testing

### Acceptance Criteria

| ID | Criterion | Test |
|----|-----------|------|
| AC-01 | One `SELECT` is sent as typed; anything else is refused by name and never sent | `NativeSqlTests` |
| AC-02 | Each of the 436 recorded audit statements is sent as typed or refused | `RecordedStatementTests` |
| AC-03 | The row limit is applied by the server, and a larger limit in the statement is lowered | `NativeSqlTests` |
| AC-04 | A caller's default limit gives way to the statement's own | `NativeSqlTests`, `RpcSqlTests` |
| AC-05 | An endpoint that is off and a missing privilege are reported as such through the daemon | `RpcSqlTests`, `TdsResultTests` |
| AC-06 | A cancel reaches the running query and ends the request | `RpcSqlTests`, live |
| AC-07 | The MCP tool refuses SQL that writes in every session | `ReadOnlyAndNotFoundErrorTests` |
| AC-08 | An export is limited and says when rows were left out | `RpcSqlTests` |
| AC-09 | Top N and DISTINCT leave the rest of the statement as typed | `queryModifiers.test.ts` |

---

## Related Specs

- [data-explorer.md](./data-explorer.md) - Data Explorer panel and notebooks
- [connection-pooling.md](./connection-pooling.md) - FetchXML execution uses pooled connections
- [mcp.md](./mcp.md) - MCP tools
- [cli.md](./cli.md) - CLI commands
- [CONSTITUTION.md](./CONSTITUTION.md) - A2 (one code path) motivates the shared `ISqlQueryService`

---

## Changelog

| Date | Change |
|------|--------|
| 2026-12-22 | SQL is one read-only `SELECT` run by Dataverse; the engine, SQL that writes, hints, plans and cross-environment statements removed (#2301) |
| 2026-11-20 | Pointers to sql-values.md |
| 2026-03-18 | Absorbed query-parity.md and query-engine-v2.md Phase 0 |
| 2026-01-23 | Initial spec |
