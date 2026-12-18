# Changelog - PPDS.Query

All notable changes to PPDS.Query will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.1.0] - Unreleased

### Changed

- Aligned with PPDS.Dataverse 1.5.0 and its refreshed Microsoft.Extensions/JWT dependency graph in the coordinated release (#1501, #1502).
- Updated SourceLink build tooling to 10.0.403 (#1498). Public APIs are unchanged; notebook/RPC target-isolation fixes are in CLI/Extension.

### Fixed

- `NOT (...)` in a WHERE clause selects the rows T-SQL selects. The FetchXML generator dropped the `NOT` of a parenthesised or general condition, so `WHERE NOT (num = 5)` returned the rows where `num` is 5, and an UPDATE or DELETE planned from such a WHERE targeted the rows it was meant to keep. `NOT` is now pushed into the conditions by De Morgan's laws under three-valued logic: a negated condition whose FetchXML operator matches NULL is guarded with `not-null` (`NOT (a = 5)` sends `ne 5` and `not-null`, `NOT (a IN (...))` sends `not-in` and `not-null`, `NOT (a LIKE ...)` the negated like and `not-null`), `NOT (a > 5)` sends `le 5`, `NOT (a IS NULL)` sends `not-null`, `NOT (a NOT IN (...))` sends `in`, and `NOT (a = NULL)` or `NOT (a IN (..., NULL))` selects no row. In a query plan (`ExecutionPlanBuilder`), a negated comparison that cannot be sent (column against column or an expression), and a `NOT` over `BETWEEN` on an expression or with a column bound, is evaluated client-side, so `NOT (a = b)` no longer returns the rows where either side is NULL. Where there is no client-side filter over the rows read (`FetchXmlGenerator` with `ClientEvaluatesUnsentConditions` off, its default, and any query Dataverse aggregates), the `NOT` rewrite applies only when every condition in the WHERE clause can be sent exactly; a WHERE clause with any condition that cannot be sent exactly, anywhere in it, is generated exactly as before (so `NOT (a = 1) AND b = c` keeps sending `a eq 1`, rather than `a ne 1` with `b = c` dropped). The rewrite applies only to the WHERE clause of a statement's own top-level single-table SELECT, UPDATE or DELETE (an UPDATE or DELETE only when it has no FROM clause or its FROM clause is exactly its target table, by name or alias), with no subquery anywhere in that WHERE clause (IN, EXISTS or scalar) and every column unqualified or qualified by the FROM table's own name or alias. Everything else is generated and filtered exactly as before, in every mode: a statement with a JOIN, a query specification planned for a subquery, CTE, set operation or the outer part of an IN/EXISTS plan, and a WHERE clause with a subquery or with a column of another table. Every WHERE condition is written on the root entity (#1614), so a negated condition on another table's column (joined, or an outer reference in a subquery) would select other rows. A `NOT` whose condition holds a variable (sent by name, #1618), a `LIKE ... ESCAPE` (ESCAPE is not sent), or a condition whose negation would still be left out (#1612: `LIKE`, `IN` or `IS NULL` on an expression, `NOT BETWEEN` on an expression), is generated and filtered as before everywhere, and so is any OR that holds such a `NOT`, nested ORs included; `BETWEEN` on an expression without `NOT` is still left out (#1612). `NOT EXISTS` and `NOT IN (SELECT ...)` are planned as before (#1615).
- An OR that holds a comparison which cannot be sent to Dataverse (for example column against column) is no longer sent with that comparison left out in a query plan. Dataverse then returned only the rows of the other conditions, so `WHERE a = b OR name = 'Beta'` lost every row where only `a = b` held, for SELECT, UPDATE and DELETE. In a query plan (`ExecutionPlanBuilder`, used by `SqlQueryService`) such an OR now sends no filter, its columns are fetched, and the client-side filter evaluates the whole OR; the other conditions of an enclosing AND are still sent. Where no client-side filter evaluates the rows read, such an OR is sent as before: `FetchXmlGenerator` gains `ClientEvaluatesUnsentConditions` (off by default), and a query Dataverse aggregates (including `-- ppds:HASH_GROUP`) keeps the previous filter, so its count is never widened to every row. An OR that holds a `NOT` generated as before is sent and filtered exactly as before, nested ORs included, and so is every WHERE clause of a statement with a JOIN. The generator no longer writes an empty `<filter>` element when none of its conditions can be sent (#1617).
- In a query plan whose WHERE clause is partly evaluated client-side, `TOP` and a caller's row cap (`QueryPlanOptions.MaxRows`) now count the rows that filter accepts, instead of limiting the Dataverse read: `SELECT TOP 3 ... WHERE a = b` returned fewer than three rows while matching rows remained. When the limit stops the read, no paging cookie is reported; `MoreRecords` is false for the query's `TOP`, and for a row cap it is true only when one more row passes the filter (that row is read to find out, which can continue to the end of the data). Such a read is not prefetched. The read has no bound other than the limit and the end of the data: when few rows match, it can read the whole table page by page; cancelling stops it. `PrefetchScanNode` stops its background reader when its consumer stops early. A request for a specific page (`PageNumber` or `PagingCookie`) reads that one page and reports its continuation as before (#1619, in part).

- `EXECUTE '<message>'` now fails with "EXECUTE '<message>' is not supported." and `EXECUTE AS USER = '<user>'` with "... is not supported: the user's systemuserid cannot be resolved."; neither error says the feature will come in a future release. Only the wording changed: both still throw `NotSupportedException` at the same point (#1748).

## [1.0.2] - 2026-10-30

### Security

- Consume PPDS.Dataverse 1.3.2, carrying `System.Security.Cryptography.Pkcs` 10.0.13 and `System.Security.Cryptography.Xml` 8.0.5 through the query dependency graph.

### Changed

- Refresh SourceLink build tooling to 10.0.401. Query behavior and public APIs are unchanged.

## [1.0.1] - 2026-09-12

### Fixed

- **DML dry-run plans nested statements without executing them** — script planning now delegates nested DML to its side-effect-free planning path instead of the execution path, while actual DML remains confirmation-gated and all hard safety blocks remain enforced ([#1401](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1401)).

### Changed

- **Dataverse dependency updated to 1.3.1** — carries the patched `System.Security.Cryptography.Xml` 8.0.4 dependency through the query package graph ([#1402](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1402)).

## [1.0.0] - 2026-04-18

First stable release. Consolidates features developed across `1.0.0-beta.1` and `1.0.0-beta.2`. Production-grade SQL query engine for Dataverse with FetchXML transpilation and an ADO.NET provider. Targets `net8.0`, `net9.0`, `net10.0`.

### Added

- **SQL language support** — Full T-SQL parsed via `Microsoft.SqlServer.TransactSql.ScriptDom`:
  - `SELECT` with columns, aliases, `TOP`, `DISTINCT`, computed expressions
  - `WHERE` with all comparison operators, `LIKE`, `IN`, `BETWEEN`, `IS NULL`, `IS NOT DISTINCT FROM`
  - `JOIN` — `INNER`, `LEFT`, `RIGHT`, `FULL OUTER`, `CROSS`, `OUTER APPLY` (FetchXML pushdown when possible; client-side hash/merge/nested-loop fallback)
  - Multi-column key support in client-side `JOIN ON` conditions
  - `GROUP BY` with aggregates (`COUNT`, `SUM`, `AVG`, `MIN`, `MAX`, `STDEV`, `STDEVP`, `VAR`, `VARP`) including expression `GROUP BY`
  - `HAVING` with aggregate predicate support
  - `ORDER BY` with `ASC`/`DESC`
  - `UNION` and `UNION ALL`
  - Subqueries — `IN (SELECT)`, `NOT IN`, `EXISTS`, `NOT EXISTS`, derived tables, scalar subqueries
  - `NOT IN` subquery rewrite to `LEFT OUTER JOIN` for FetchXML pushdown
  - Window functions — `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `CUME_DIST`, `PERCENT_RANK` with `PARTITION BY` and `ORDER BY`
  - Common Table Expressions (`WITH ... AS`) including recursive CTEs
  - `CASE`/`WHEN`/`THEN`/`ELSE` and `IIF`
  - Expression evaluation — `ISNULL`, `COALESCE`, `NULLIF`, `CAST`, string and date functions (`DATEADD`, `DATEDIFF`, `DATEPART`, `YEAR`, `MONTH`, `DAY`, `GETDATE`, `GETUTCDATE`, `TIMEFROMPARTS`)
  - `OPENJSON` table-valued function and `JSON_MODIFY` with array path support
- **DML** — `INSERT` (with `VALUES` or `SELECT`), `UPDATE`, `DELETE` with safety guards and configurable row caps. `INSERT ... SELECT` with ordinal mapping. `SELECT INTO #temp` for script-scoped temporary tables.
- **Scripting and flow control** — `DECLARE`/`SET` variable assignment, `IF`/`ELSE`, `WHILE`/`BREAK`/`CONTINUE`, and `@@ERROR` / `ERROR_MESSAGE()` session tracking.
- **Execution engine** — Volcano iterator model for streaming results. Pipeline: `SQL Text → ScriptDom Parser → SQL AST → Query Planner → Execution Plan → FetchXML Transpiler → FetchXML (pushed down) → Volcano Iterators → Streaming rows`.
- **FetchXML transpilation** from SQL AST; filters, joins, and aggregates pushed to Dataverse when possible.
- **Prefetch scan node** — Page-ahead buffering for improved streaming throughput.
- **TDS endpoint routing** — Automatic routing of compatible queries to the SQL endpoint.
- **Parallel partitioned aggregates** — Accurate `COUNT(*)` beyond the Dataverse 50K limit via date-range partitioning, with adaptive retry (binary date-range splitting) when partitions exceed limits.
- **`IndexSpoolNode`** for correlated subquery caching; **`TableSpoolNode`** for in-memory result materialization.
- **`EXPLAIN`** — Query plan inspection with pool and parallelism metadata.
- **Query hints** — `OPTION()` hints and comment-based hint parser. Eight `ppds:` hints integrated into execution and routing: `USE_TDS`, `NOLOCK`, `HASH_GROUP`, `MAX_ROWS`, `MAXDOP`, `BATCH_SIZE`, `BYPASS_PLUGINS`, `BYPASS_FLOWS`.
- **ADO.NET provider** — `PpdsDbConnection`, `PpdsDbCommand` (parameterized), `PpdsDbDataReader` (streaming), and `PpdsDbProviderFactory` for idiomatic .NET consumption and discoverability.
- **Cross-environment queries** — `[environment].[entity]` bracket syntax; smart label detection for 2-part references; `RemoteScanNode` for remote FetchXML execution.
- **Metadata query system** — Queryable entity/attribute schema access.
- **FetchXML IntelliSense** — `FetchXmlCompletionEngine` provides cursor-aware completions (element names, attribute names, operators, filter types, boolean flags); wired through CLI daemon, TUI, and VS Code extension.
- **Safety and protection** — DML safety guard with configurable thresholds and environment protection levels; `QueryExecutionException` with structured error codes for programmatic handling.

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Query-v1.1.0...HEAD
[1.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Query-v1.0.2...Query-v1.1.0
[1.0.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Query-v1.0.1...Query-v1.0.2
[1.0.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Query-v1.0.0...Query-v1.0.1
[1.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Query-v1.0.0
