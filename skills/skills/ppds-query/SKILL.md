---
name: ppds-query
description: Query Microsoft Dataverse data with PPDS — one read-only SQL SELECT that Dataverse runs itself (joins, subqueries, aggregates, window functions), raw FetchXML, CSV and JSON output, and query history. Use when the user wants to read, filter, join, aggregate, count, or analyze Dataverse records, find the records that need a correction, run FetchXML, or recall a previous query. SQL cannot change records; use ppds-data for that. Read ppds-core first for auth and safety rules.
license: MIT
metadata:
  ppds_cli_version_tested: "2.0.0-rc.1"
  ppds_mcp_version_tested: "2.0.0-rc.1"
---

# PPDS Query — read Dataverse with SQL or FetchXML

`ppds query sql` runs one read-only `SELECT`. Dataverse executes it itself,
through its SQL (TDS) endpoint, and PPDS returns what Dataverse returned.
`ppds query fetch` runs FetchXML.

This skill describes CLI 2.0. Exact flags: [references/cli-query.md](references/cli-query.md).
If `ppds query sql --help` offers `--tds`, the CLI is older than 2.0. Its SQL can return rows
the statement did not ask for, and can change the wrong records: tell the user
to update, and use `ppds query fetch` until then. The same goes for an MCP server
whose `ppds_query_sql` description says "transpiled to FetchXML": use
`ppds_query_fetch` there.

**Surface routing**: CLI `ppds query sql` ↔ MCP `ppds_query_sql`;
CLI `ppds query fetch` ↔ MCP `ppds_query_fetch`. Prefer the CLI in a
terminal; prefer MCP when the host has no shell. History is CLI-only.

## SQL

```bash
ppds query sql "SELECT TOP 10 name, revenue, statecodename FROM account WHERE statecode = 0 ORDER BY revenue DESC"
ppds query sql "SELECT a.name, c.fullname FROM account a JOIN contact c ON c.parentcustomerid = a.accountid"
ppds query sql "SELECT owneridname, COUNT(*) AS total FROM account GROUP BY owneridname HAVING COUNT(*) > 10"
ppds query sql --file ./report.sql --output-format Json   # SQL from a file, JSON to stdout
ppds query sql "SELECT accountid, name FROM account" --output-format Csv --output accounts.csv   # a new UTF-8 file
```

- **Works:** joins, subqueries, `UNION`, `EXCEPT`, `GROUP BY`, `HAVING`, window
  functions, `TOP`, and `OFFSET … FETCH`.
- **Refused, and nothing runs:** `INSERT`, `UPDATE`, `DELETE`, `SELECT INTO`,
  `WITH`, and more than one statement. Write a `WITH` query as a subquery.
- **Labels:** choices and lookups hold a code or an id. The label is its own
  column with `name` added, such as `statecodename` or `owneridname`.
- **Row limit:** 5,000 rows, unless `--top` or the statement's own `TOP` or
  `FETCH` says otherwise. PPDS says on stderr when the limit cut the result;
  never present that as complete. With `--output-format Csv` the default limit is an error
  instead (`Query.ResultIncomplete`), and no rows are written. To count, use
  `COUNT(*)`.
- **More rows:** raise `--top`, or read on with a unique order:
  `ORDER BY name, accountid OFFSET 5000 ROWS FETCH NEXT 5000 ROWS ONLY`.
- **One environment per query.** To compare two environments, run the query in
  each with `--environment <url>`.
- **The endpoint can be off.** `Query.TdsConnectionFailed` says what an
  administrator must switch on, or which privilege the account lacks. FetchXML
  needs neither, so offer `ppds query fetch` in the meantime.

## FetchXML

Use it for operators that SQL lacks (`last-x-days`, `under`, `eq-userid`), for an
existing query, or when the SQL endpoint is off:

```bash
ppds query fetch "<fetch top='5'><entity name='account'><attribute name='name'/></entity></fetch>"
ppds query fetch --file ./active-accounts.xml --output-format Json
```

Give every `<link-entity>` an `alias`. Its columns are then named
`alias.column`, such as `c.fullname`, in every output format.

One request returns at most 5,000 rows (500 for an elastic table), and a larger
`--top` does not change that. Read further with `--page 2` and so on. A
`distinct` or grouped query then needs an `<order>`: without one, rows can come
twice or be missing.

## Changing records

SQL only finds the records. The change goes through `ppds data update` or
`ppds data delete`, which preview it first (ppds-data skill):

- A condition on the table itself decides: use `--filter`.
- A join or a subquery decides: select the ids into a CSV file and pass it with
  `--file`. See "Correct records that a query selects" in ppds-data.

## History

```bash
ppds query history list            # recall past queries
ppds query history execute <id>    # run one again
```

## Common mistakes (do not invent these)

| Wrong | Correct |
|-------|---------|
| `LIMIT 10` | `SELECT TOP 10 ...` or `--top 10` |
| `--limit 10` / `--max-rows 10` | `--top 10` |
| `ppds query sql --fetchxml "<fetch>..."` | `ppds query fetch "<fetch>..."` |
| `ppds sql "..."` | `ppds query sql "..."` |
| `--format json` | `--output-format Json` (`Csv` also works on `query sql`, `query fetch`, `query history execute`) |
| `ppds query sql "UPDATE ..."`, with or without `--confirm` | `ppds data update` (ppds-data) |
| `--tds`, `--show-fetchxml`, `--explain`, `--dry-run`, `--page` on `query sql`, or `ppds query explain` | removed in 2.0 |
| `[other-org].[account]` | one query for each environment, with `--environment <url>` |

## Skill boundaries

| Need | Use instead |
|------|-------------|
| Change or delete records, CSV load, truncate, moving data between environments | ppds-data |
| Entity/attribute structure (what columns exist, types, option sets) | ppds-metadata (`ppds metadata attributes <entity>`) or MCP `ppds_data_schema` |
| Why a plugin fired or failed | ppds-plugins (trace recipe) |
| Auth, environment selection, error-code meanings | ppds-core |
