---
title: "Data-correctness notice: SQL in PPDS 1.x"
description: SQL run through PPDS 1.x can return or change the wrong rows
sidebar_position: 1
---

# Data-correctness notice: SQL in PPDS 1.x

> **Fixed in 2.0.0.** Update PPDS CLI, PPDS for VS Code and PPDS.Mcp to 2.0.0 or later. PPDS.Query is no longer published and has no fixed version. Read the [upgrade guide](../../guides/upgrade-to-2.0.md) before you update.

**Affected:** PPDS CLI 1.4.3 and earlier, the VS Code extension 1.6.3 and earlier, the MCP server 1.2.2 and earlier, and PPDS.Query 1.0.2 and earlier. There is no fixed 1.x version.

The SQL translator in PPDS.Dataverse 1.0.0-beta.3 to 1.0.0-beta.5 can return the wrong rows too. It only reads. Later betas and the stable 1.x versions of PPDS.Dataverse do not contain it, so update to 2.0.1 or later if you use one of these three.

## What is wrong

SQL run through PPDS can return rows the statement did not ask for, and an UPDATE or DELETE can change rows the WHERE clause did not select. In some cases the filter is dropped entirely, so the statement applies to every row in the table. PPDS does not report an error when this happens.

An INSERT, UPDATE or DELETE that names another environment, such as `UPDATE [QA].dbo.account ...`, can change the environment you are connected to instead. This can happen with default settings. It affects the CLI and the VS Code extension, not the MCP server.

A November 2026 audit compared 436 SELECT statements against Dataverse. 129 returned wrong rows, values, order or columns without an error, and 7 crashed.

This applies to `ppds query sql`, `ppds query history execute`, the terminal UI, Data Explorer and notebooks in VS Code, and the `ppds_query_sql` MCP tool, which runs only SELECT.

## Statements known to be affected

- `NOT (...)`, which can select the opposite rows
- `<>`, `!=`, `NOT IN` and `NOT LIKE`, which also match rows where the column is NULL
- `NOT IN (subquery)`, which can return every row
- A WHERE condition on an expression, a variable, or a column of a joined table
- `UPDATE TOP (n)` and `DELETE TOP (n)`, which ignore the limit and can change every row the WHERE selects
- `INSERT ... SELECT ... WHERE`, which ignores the WHERE
- `MERGE`, which reports inserts that were not made
- The `BYPASS_PLUGINS` and `BYPASS_FLOWS` hints, which are reported as applied but are not applied to writes

The full list is in [#1608](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1608) and [#1610](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/1610).

## What to do

1. Update to PPDS 2.0. Read the [upgrade guide](../../guides/upgrade-to-2.0.md) first.
2. Until then, do not run SQL INSERT, UPDATE, DELETE or MERGE with these versions.
3. If you have run SQL writes against an environment that matters, check its audit history for changes you did not intend. If a statement named another environment, check the environment you were connected to as well.
4. Do not rely on a SQL result of these versions for a decision without checking it another way, such as a FetchXML query.

## The fix

PPDS 2.0 replaced the SQL engine. SQL is read-only and is run by Dataverse itself, and SQL writes are refused. To change records, use [`ppds data update`](../cli/data/update.md), [`ppds data delete`](../cli/data/delete.md) or [`ppds data load`](../cli/data/load.md). The [upgrade guide](../../guides/upgrade-to-2.0.md) says what changed in them. PPDS 1.x will not receive a fix.

Updating does not repair records that a 1.x statement changed: see [What to do](#what-to-do), step 3.
