---
title: Run your first query
description: Connect to a Dataverse environment and read one account from a notebook or terminal.
---

Read one account from an environment where you have permission to view accounts. Have its Dataverse URL ready. Choose the path you want to use.

:::warning[Data-correctness notice]

SQL run through PPDS 1.x can return rows the statement did not ask for, and an UPDATE or DELETE can change rows the WHERE clause did not select. Do not run SQL INSERT, UPDATE, DELETE or MERGE with these versions. Read the [data-correctness notice](../reference/releases/data-correctness-1x.md).

:::

## In VS Code

1. Install [PPDS for VS Code](https://marketplace.visualstudio.com/items?itemName=JoshSmithXRM.power-platform-developer-suite). The extension includes its own CLI.
2. Open PPDS in the activity bar and sign in with a profile that can access your environment.
3. In the Command Palette, run **PPDS: New Notebook**. Use **Select Notebook Environment** in the notebook toolbar and confirm the target.
4. In a SQL cell, run the following query.

```sql
SELECT TOP 1 name, accountid FROM account
```

Check the environment shown with the result. You can save the notebook and rerun the same question later.

## In a terminal

[Install PPDS CLI](installation.md#cli-installation). Replace the example URL in both commands with your environment URL. If you already have an active profile for this account, skip profile creation.

```bash
ppds auth create --environment https://yourorg.crm.dynamics.com
ppds auth who
ppds query sql "SELECT TOP 1 name, accountid FROM account" --environment https://yourorg.crm.dynamics.com
```

## Read the result

Expect at most one row with an account name and ID. A successful query with zero rows means no accounts were visible to that identity. An access error calls for checking the profile, environment, and table permissions. The query only reads data.

Next, [see how the tools connect](../guides/consumption-patterns.md) or look up [SQL command options](../reference/cli/query/sql.md).
