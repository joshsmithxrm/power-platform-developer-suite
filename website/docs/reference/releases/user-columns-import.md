---
title: "Notice: user columns overwritten by data import"
description: Up to 2.0.1, ppds data import can replace the user in a column of an existing record with the user who runs the import
sidebar_position: 4
---

# Notice: user columns overwritten by data import

> **Fixed in 2.0.2.** Update PPDS CLI and PPDS.Migration to 2.0.2 or later. If you stay on an earlier version, follow the steps below.

**Affected:** PPDS CLI 1.0.0-beta.10 through 2.0.1, and PPDS.Migration 1.0.0-beta.5 through 2.0.1. There is no fixed 1.x version. `ppds data copy`, the VS Code extension and the MCP server are not affected.

## What is wrong

`ppds data import --user-mapping` replaces the users in your data with the users that the mapping file names. If the file doesn't name a user, the import wrote **the user who runs the import** into that column. On a record that already existed, this replaced the value that was there. The import did not fail.

This happens in every column that refers to a user, for example a reviewer, an approver or the preferred user of a contact. It happens with `useCurrentUserAsDefault="true"`, which `ppds data users` writes into the file and which also applies if the file doesn't say anything. It does not happen if the file sets `defaultUserId`: that user is written then.

**Versions before 2.0.0 do more:**

- They also replace the owner of an existing record, and they treat a team like a user. If the file doesn't name the team, the user who runs the import is written in its place. With `defaultUserId`, the column gets the ID of that user as if it were a team.
- They also do it without a mapping file, if you use `--strip-owner-fields`. The owner is then left out, but other columns that refer to a user or a team get the user who runs the import.

From 2.0.0 the import says how many records this affected, and in which columns ("The importing user was written there instead."). Earlier versions say nothing.

## Am I affected?

You can be if you ran `ppds data import` with an affected version, over records that already existed, and one of these is true:

- You used `--user-mapping`, and the data had users that are not in the file. Before 2.0.0, this applies to teams too.
- You used `--strip-owner-fields` with a version before 2.0.0.

In your own code, it applies if you call the importer of PPDS.Migration with `ImportOptions.UserMappings` and `ImportOptions.CurrentUserId`, and don't turn off `UseCurrentUserAsDefault`.

## What to check

1. Find the user who ran the import: your account, or the application user of your pipeline.
2. In each table that you imported, look for records in which a user column names that user, and that were modified when the import ran or later. Before 2.0.0, check the owner too.
3. If auditing was on for the table and the column, the audit history of the record shows the earlier value. PPDS cannot bring it back. Without auditing, use a backup of the environment, or an export from before the import.

New records can have the wrong user too: they got the user who ran the import instead of no user.

## What to do until you update

Do one of these before you import:

- **Map every user** who appears in the data, or set `defaultUserId` in the mapping file to a user that you choose. That user is then also written to existing records. **Before 2.0.0 this is not enough if the data refers to teams:** add every team by hand too, as `<mapping sourceId="..." targetId="..." />` with the ID of the team in the source and in the target. Otherwise use one of the other two ways.
- **Leave the columns out of the data.** Name them in `--exclude-attributes` when you run `ppds data schema`, and export again.
- **Set `useCurrentUserAsDefault="false"`** in the mapping file. The import then sends the user of the source, also as owner. A record fails if the target doesn't have that user. With `--strip-owner-fields` and a version before 2.0.0, use a mapping file that contains only `<mappings useCurrentUserAsDefault="false" />`.

## The fix

From 2.0.2 the import leaves such a column out. An existing record keeps its value. For a new record no value is sent, so the column is empty unless Dataverse fills it in. The import says how many records this affected, and in which columns. If Dataverse refuses a new record because it requires the column, the error names the column ([#2521](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2521)).

The owner of an existing record, references to a team, and `--strip-owner-fields` without a mapping file are fixed since 2.0.0 ([#2061](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2061), [#2038](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2038)).
