# Changelog - PPDS.Query

All notable changes to PPDS.Query will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.1.0] - Unreleased

### Changed

- Aligned with PPDS.Dataverse 1.5.0 and its refreshed Microsoft.Extensions/JWT dependency graph in the coordinated release (#1501, #1502).
- Updated SourceLink build tooling to 10.0.403 (#1498). SQL engine source and public APIs are unchanged; notebook/RPC target-isolation fixes are in CLI/Extension.

### Fixed

- **Breaking: parsing, planning and FetchXML generation can no longer overflow the stack and end the process, and a very large text that parsed before is refused (#1952).** `QueryParser.Parse` and `TryParse`, `ExecutionPlanBuilder.Plan` and `PlanStatement`, `FetchXmlGenerator.Generate`, and the IntelliSense entry points (`SqlValidator`, `SqlCursorContext`, `SqlSourceTokenizer`) run their work on a dedicated thread with a 1 GiB stack (inline when already on one). Before lexing, a text with more `/*` than the lexer can nest is refused; before parsing, a text with more counted tokens (every token except numeric and string literals and commas) than the parser can be shown to handle is refused, with `QueryNestedTooDeeplyException` (code `Query.NestedTooDeeply`; not a `QueryParseException`). The limits are about 223,000 counted tokens and 1,340,000 `/*` on Linux x64, 203,000 and 1,218,000 on Windows x64, and 74,400 and 447,000 on macOS and Arm until measured. `SqlValidator` walks the tree on the same large-stack thread, so it never refuses a text the parser and planner admit for want of stack on the thread that called it. Every recursive walk over the tree, the plan and compiled expressions checks the stack and refuses with the same exception. `TryParse` throws it too. A refused text is not parsed; `SqlValidator` returns it as one diagnostic, `SqlCursorContext` falls back, `SqlSourceTokenizer` returns one error span. T-SQL TRY/CATCH in a script does not catch it. What breaks: a statement over the bound that parsed before is now refused before anything runs. The bound is about 223,000 counted tokens on Linux x64, 203,000 on Windows x64 (both measured), and 74,400 on macOS and Arm until those are measured. In practice that is an `INSERT ... VALUES` of more than about 111,000 rows on Linux x64, 101,000 on Windows x64 or 37,000 on macOS and Arm, each row counting its two parentheses, or a script of more than about 24,800 short statements such as `UPDATE account SET name = 'x' WHERE accountid = '…';` on Linux x64 (22,500 on Windows x64, 8,200 on macOS and Arm). Split such a statement or script into parts.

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
