---
title: "Notice: wrong targets and wrong data, fixed in 2.1.0"
description: Faults up to PPDS 2.0.2 in which a command or panel changed something other than what you chose, wrote or copied wrong data, or reported a setting or a result that was not true
sidebar_position: 7
---

# Notice: wrong targets and wrong data

> **Fixed in 2.1.0.** Update PPDS CLI, PPDS for VS Code, the MCP server, PPDS.Dataverse and PPDS.Migration to 2.1.0 or later. If you stay on an earlier version, follow [the steps at the end](#what-to-do-until-you-update). For the faults in 20, 21, 23, 24 and 29, 2.1.0 adds a warning but does the same as before. 2.1.1 fixes 29 for `data import` and `data copy`.

In these versions, commands and panels could leave an environment unprotected (1), change or read something other than what you chose (2 to 6, 8, 9, 17, 25 and 27), write or copy wrong data (10 to 16, 18, 20 to 24, 26 and 29), or show a result that is not true (7, 19, 28, 30 and 31). In most cases they reported success, so check your own data even if you saw no error.

**Affected:** all of them up to 2.0.2. Each fault began in a different version, which its section names. There is no fixed 1.x version.

**Find what concerns you.** Look only at the sections for what you used; each says who is affected and what to check.

| You used | Read |
|---|---|
| `data import`, `data copy` | 10 to 15, 20, 21, 29 |
| `data load` | 14, 22, 29, and [`--key`](#what-is-refused-from-210) |
| `data schema`, `data export` | 15, 21, 23, 24 |
| `plugins deploy`, `clean` or `extract` | 2, 3 |
| `forms`, `views`, `model-driven-app` | 4, 5, 25, 28, and [what is refused](#what-is-refused-from-210) |
| `metadata`, `custom-apis` | 7, 28, and [what is refused](#what-is-refused-from-210) |
| `solutions components`, `webresources list --solution`, `schema compare` | 28 |
| `query fetch` | 30, 31 |
| `env config`, `auth` | 1, 6, and [`auth create`](#also-fixed-a-failed-auth-create-removes-a-secret-that-other-profiles-use) |
| VS Code: Data Explorer and notebooks | 9, 19, 27, 30, 31 |
| VS Code: other screens | 1, 8, 17, 18, 26, 28 |
| The MCP server | 6, 28, 30, 31 |
| PPDS.Dataverse in your own program | 7, 28, 30, 31 |
| PPDS.Migration in your own program | 10 to 16, 20, 21, 23, 24, 29 |

| | Fault | Affected |
|---|---|---|
| 1 | `env config` without `https://` protects nothing | CLI 1.0.0-beta.13 to 2.0.2; writes without confirmation in CLI and VS Code 2.0.0 to 2.0.2 |
| 2 | `plugins deploy` and `plugins clean` mix up similar steps | CLI 1.3.0 to 2.0.2 |
| 3 | `plugins extract` switches a step back on | CLI 1.0.0-beta.12 to 2.0.2 |
| 4 | `model-driven-app` changes another app | CLI 1.2.0 to 2.0.2 |
| 5 | `forms remove-subgrid` removes another sub-grid | CLI 1.2.0 to 2.0.2 |
| 6 | A profile named with a number is mixed up with an index | CLI 1.0.0-beta.12 to 2.0.2; PPDS.Mcp 1.0.0-beta.2 to 2.0.2 |
| 7 | `metadata relationships --type` reports 0 for an unknown type | CLI 1.0.0-beta.7 to 2.0.2; PPDS.Dataverse 1.0.0-beta.3 to 2.0.2 |
| 8 | Web Resources publishes rows that don't look selected | VS Code 0.7.0 to 2.0.2 |
| 9 | Saving an unreadable notebook replaces its content | VS Code 0.7.0 to 2.0.2, perhaps earlier |
| 10 | `data import` and `data copy` reset the status reason of active records | CLI 1.0.0-beta.14 to 2.0.2; PPDS.Migration 1.0.0-beta.8 to 2.0.2 |
| 11 | They leave active products as drafts | as 10 |
| 12 | They publish duplicate detection rules that are switched off | as 10 |
| 13 | They run plug-ins and flows on state changes despite `--bypass-plugins` and `--bypass-flows` | as 10 |
| 14 | `data load` and `data import` lose values of columns named in another case | `data load`: CLI 1.0.0-beta.7 to 2.0.2; `data import`: CLI and PPDS.Migration 1.0.0-beta.1 to 2.0.2 |
| 15 | `data import` doesn't move dates that the whole package marks as relative | CLI and PPDS.Migration 1.0.0-beta.1 to 2.0.2 |
| 16 | Files exported by a program lose their names | PPDS.Migration 1.0.0-beta.8 to 2.0.2 |
| 17 | A command in the Profiles view acts on another profile | VS Code 0.7.0 to 2.0.2, perhaps earlier |
| 18 | Editing a Yes/No environment variable can switch it off | VS Code 0.7.0 to 2.0.2, perhaps earlier |
| 19 | FetchXML converted to SQL returns other rows | VS Code 0.7.0 to 2.0.2, perhaps earlier |
| 20 | `data import` and `data copy` leave active quotes as drafts, and submitted or invoiced orders as active | as 10; **2.1.0 only warns** |
| 21 | They update records that the package says not to update | CLI and PPDS.Migration 1.0.0-beta.1 to 2.0.2; **2.1.0 only warns** |
| 22 | `data load --generate-mapping` picks one of several columns with the same display name | CLI 1.0.0-beta.7 to 2.0.2 |
| 23 | `data schema` ignores a misspelled column name, so a column you exclude is exported | CLI and PPDS.Migration 1.0.0-beta.1 to 2.0.2; **2.1.0 only warns** |
| 24 | `data schema` leaves out file columns without a word | as 23; **2.1.0 only warns** |
| 25 | `forms` commands change a form in another way than you asked | CLI 1.2.0 to 2.0.2 |
| 26 | Editing a text environment variable joins its lines | VS Code 0.7.0 to 2.0.2, perhaps earlier |
| 27 | "Open in Notebook" doesn't keep the Data Explorer's environment | VS Code 0.7.0 to 2.0.2, perhaps earlier |
| 28 | Lists that were incomplete or wrong, such as `solutions components` | CLI 1.0.0-beta.7 to 2.0.2 and VS Code 0.7.0 to 2.0.2; the section names the first version for each list |
| 29 | A created record gets a column's default where the source has no value | `data import`, `data copy`: CLI and PPDS.Migration 1.0.0-beta.1 to 2.0.2; `data load`: CLI 1.0.0-beta.7 to 2.0.2; **2.1.0 only warns; 2.1.1 fixes import and copy** |
| 30 | A FetchXML query sorted by a choice column loses rows after the first page | CLI 1.0.0-beta.7 to 2.0.2; VS Code up to 2.0.2; PPDS.Mcp and PPDS.Dataverse up to 2.0.2 |
| 31 | A FetchXML query from a table to its many side loses rows after the first page | as 30 |
| – | [A failed `auth create` removes a secret that other profiles use](#also-fixed-a-failed-auth-create-removes-a-secret-that-other-profiles-use) | CLI 1.0.0-beta.6 to 2.0.2; VS Code 0.7.0 to 2.0.2, perhaps earlier |

Some smaller faults, such as filters of Quick Find views and status reasons added under the wrong state, are listed only under [what is refused from 2.1.0](#what-is-refused-from-210), with what to check.

## 1. An environment marked as Production without `https://` is not protected

**Affected:** PPDS CLI 1.0.0-beta.13 through 2.0.2 save the entry without effect. Writes run without a confirmation because of it only from 2.0.0 through 2.0.2, in the CLI and in PPDS for VS Code, which reads the same settings.

`ppds env config contoso.crm.dynamics.com --type Production` says that the configuration was saved, but PPDS never finds the entry when it connects. The same happens with a name instead of an address.

**Am I affected?** Only if you saved an entry without `https://`. What follows depends on the version:

- **2.0.0 to 2.0.2:** PPDS asks Dataverse for the type instead. Writes run without the confirmation only if Dataverse reports a type that is not production, such as a sandbox, developer or trial environment. An environment that Dataverse reports as production, or whose type can't be read, still asks.
- **1.x:** in `query sql` and `api request`, an environment without a working entry counts as Production, so the confirmation is not lost.
- **In every version,** if the same environment also has an entry with `https://`, that one counts, with the type it names.

**What to check:** run `ppds env config --list`. Every entry shown without `https://` has no effect.

**In 2.1.0,** `env config` saves the https address itself and refuses a value that is no address. Old entries still have no effect: set each one again. You can then remove the old one with `--remove`, which 2.0.x can refuse.

## 2. `plugins deploy` and `plugins clean` mix up similar steps

**Affected:** PPDS CLI 1.3.0 through 2.0.2. Earlier versions match steps by name and don't have this fault.

When a plug-in class has several steps on the same message, table, stage and mode, PPDS sorts them by execution order, then filtering attributes, and only then name, and pairs the file with Dataverse in that order. After you add, remove or edit one, the others can shift:

- `plugins deploy` can write a step onto the record of its sibling. That record keeps what the file doesn't state, such as the sibling's secure configuration.
- `plugins clean` and `plugins deploy --clean` can delete the wrong step, together with its secure configuration.

**Am I affected?** Only if a class has two or more such steps in the file or in Dataverse, and they differed between the two when you ran one of these commands. PPDS then warned that "Multiple plugin steps share the functional identity".

**What to check:** in each environment you deployed to, compare these steps with the registration file: name, execution order, filtering attributes and configuration. Check the secure configuration by hand. `plugins diff` doesn't compare it, and up to 2.0.2 it pairs steps in the same wrong way.

**In 2.1.0,** a step is paired by its name if that name occurs once in the file and once in Dataverse. The rest is still paired by order, with a warning. So give each of these steps its own name: without one, they all get the same default name.

## 3. `plugins extract` switches a step back on

**Affected:** PPDS CLI 1.0.0-beta.12 through 2.0.2.

If you run `plugins extract` over an existing registration file of version `1.0`, or one without a version, it writes `"enabled": true` for a step that the file had set to `false`. The next `plugins deploy` then switches the step on in Dataverse.

**Am I affected?** Only if your registration file has steps with `"enabled": false` and you extracted into it again.

**What to check:** look in the history of the file for `"enabled": false` that became `true`. Then look whether the step is on in the environments you deployed to.

**In 2.1.0,** extract keeps the value. In a file of version `2.0` it still resets it, as documented.

## 4. `model-driven-app` commands change another app

**Affected:** PPDS CLI 1.2.0 through 2.0.2, and the 1.2.0 release candidates.

If `--app` matches two apps, the command takes whichever Dataverse returns first. That happens if two apps have the same display name, or if one app's display name is another's unique name.

**Am I affected?** Only if two of your apps share a name in this way.

**What to check:** look at the navigation, tables, forms and views of both apps.

**In 2.1.0,** an exact unique name wins. A name that still matches several apps is refused with `ModelDrivenApp.AppAmbiguous` and their unique names.

## 5. `forms remove-subgrid` removes another sub-grid

**Affected:** PPDS CLI 1.2.0 through 2.0.2, and the 1.2.0 release candidates.

If several sub-grids on a form have the label you give, the command removes the first one and says nothing about the others. It also does this if you give the name of one sub-grid and an earlier one has that text as its label.

**What to check:** the forms from which you removed a sub-grid with this command. Is the right one gone?

**In 2.1.0,** an exact name wins. A label that several sub-grids have is refused with `Forms.AmbiguousElement` and their names.

## 6. A profile named with a number is mixed up with an index

**Affected:** `ppds auth select --name` and `ppds auth delete --name` in PPDS CLI 1.0.0-beta.12 through 2.0.2, and `ppds-mcp-server --profile` in PPDS.Mcp 1.0.0-beta.2 through 2.0.2.

A number is always read as an index. `ppds auth delete --name 2` deletes the profile at index 2, not the profile named `2`. The MCP server starts with the profile at index 2 and works in its environment. From 2.0.0 the server only reads. In 1.x its tools could also write there.

**Am I affected?** Only if a profile's name is a number.

**What to check:** run `ppds auth list`. Is a profile missing, or is another one active than you expect? For the MCP server, check which profile and environment your session used. With PPDS.Mcp 1.x, look in that environment for changes that you expected in the other one.

**In 2.1.0,** the two CLI commands take the name first. The MCP server refuses a number that is one profile's index and another's name.

## 7. `metadata relationships --type` reports 0 for a type it doesn't know

**Affected:** PPDS CLI 1.0.0-beta.7 through 2.0.2, and `GetRelationshipsAsync` in PPDS.Dataverse 1.0.0-beta.3 through 2.0.2.

`--type one-to-many` reports 0 relationships and success. The types are `OneToMany`, `ManyToOne` and `ManyToMany`; upper and lower case don't matter.

**What to check:** scripts and code that pass another spelling and concluded that a table has no relationships.

**In 2.1.0,** an unknown type is refused, and the message names the three types.

## 8. Web Resources in VS Code publishes rows that don't look selected

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2.

Every row you click stays chosen, and so does every file you open from its name. Only the row you clicked last is highlighted. **Publish** publishes all the chosen ones, which can put changes live that someone else was still working on.

**Am I affected?** You can be if you clicked or opened more than one web resource before you chose **Publish**.

**What to check:** the web resources that you clicked or opened in that panel. Was one published that wasn't ready?

**In 2.1.0,** every chosen row is highlighted, the button shows how many there are, and opening a file doesn't choose it.

## 9. Saving an unreadable notebook in VS Code replaces its content

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2. The first affected version is not pinned down: the 0.5.0 pre-release already had notebooks and is probably affected, but it has no release tag to check.

A `.ppdsnb` file that can't be read, for example because of merge conflict markers or a mistake from editing by hand, opens as a notebook with one example query. The next save writes that over your file.

**What to check:** notebooks that contain only `SELECT TOP 10 * FROM account`, although you had other queries in them. Restore them from source control, a backup or the Timeline view of VS Code.

**In 2.1.0,** the notebook shows an error and the file stays as it is. Open it as text to repair it.

## Also fixed: a failed `auth create` removes a secret that other profiles use

**Affected:** PPDS CLI 1.0.0-beta.6 through 2.0.2, and creating a profile in PPDS for VS Code 0.7.0 through 2.0.2. For VS Code the first affected version is not pinned down: the 0.5.0 pre-release is probably affected, but it has no release tag to check.

PPDS stores one secret for each application ID or user name. If `auth create` failed, for example because `--environment` was missing or the sign-in was refused, it removed that secret. Other profiles with the same application or user could then no longer sign in. No data in Dataverse is touched.

**What to check:** if a profile that worked before can't sign in, look for a failed `auth create` with the same application ID or user name. Create a profile with the right secret again: when it succeeds, the secret is stored for all of them.

**In 2.1.0,** the secret is stored only after the sign-in succeeded.

## Wrong data written by earlier versions

These faults wrote wrong data, left data out, or did something that you had switched off, and reported success. Those in sections 19, 28, 30 and 31 write nothing but show wrong or incomplete results, and the one in section 27 runs a query on another environment. Their fixes refuse nothing, except for one case in section 15 and four in section 31. For sections 20, 21, 23, 24 and 29, 2.1.0 does the same as before but says so with a warning. "PPDS.Migration" means your own programs that use that package.

To check one table in both environments, give each query below with `--environment`, once for the source and once for the target.

### 10. `data import` and `data copy` reset the status reason of active records

**Affected:** PPDS CLI 1.0.0-beta.14 through 2.0.2, and PPDS.Migration 1.0.0-beta.8 through 2.0.2. Earlier versions send the status reason with the record.

The import leaves the status reason out of every record it writes, and sets it afterwards only for records that are not active. A new record that is active gets the default reason, and an existing one keeps the reason it had. The import reports success.

**Am I affected?** Only if active records in your source have a status reason other than the default, such as a project that is "Approved" or a case that is "On Hold". Closed and inactive records got theirs.

**What to check:** count the reasons in the source and the target, for each table you imported. For example, for a table `new_project`:

`ppds query sql "SELECT statuscode, COUNT(*) AS records FROM new_project WHERE statecode = 0 GROUP BY statuscode"`

The right value is in the source, or in `data.xml` in the package.

**In 2.1.0,** the reason is set after the records are written. Importing the same package again repairs it, but also writes all other columns of the package over changes made since. A record that is active in the source and inactive in the target stays as it is, with a warning.

### 11. `data import` and `data copy` leave active products as drafts

**Affected:** PPDS CLI 1.0.0-beta.14 through 2.0.2, and PPDS.Migration 1.0.0-beta.8 through 2.0.2. Earlier versions have no step that sets the state of a product; what they leave behind was not checked.

The import takes the state Active of a product for Draft, so it doesn't publish the product. A new product stays an unpublished draft that sellers can't pick, and the import reports success.

**Am I affected?** Only if you imported the table `product` into an environment that didn't have these products as active ones. Some environments are set to create products without a product family as active. Those products are right.

**What to check:** list the drafts in the target and compare them with the source:

`ppds query sql "SELECT name, productnumber FROM product WHERE statecode = 2"`

**In 2.1.0,** active products are published after the import, a product family before its children. Drafts stay drafts. Until then, publish the products in Dynamics 365 Sales.

### 12. `data import` and `data copy` publish duplicate detection rules that are switched off

**Affected:** PPDS CLI 1.0.0-beta.14 through 2.0.2, and PPDS.Migration 1.0.0-beta.8 through 2.0.2. Earlier versions publish no rules.

After the import, every imported rule is published, also one that is unpublished in the source. It then starts to report duplicates in the target.

**Am I affected?** Only if you imported the table `duplicaterule` and one of the rules was unpublished.

**What to check:** list the published rules in both environments. Unpublish those that are not published in the source, if you don't want them.

`ppds query fetch "<fetch><entity name='duplicaterule'><attribute name='name'/><filter><condition attribute='statecode' operator='eq' value='1'/></filter></entity></fetch>"`

**In 2.1.0,** a rule that is unpublished in the package stays unpublished. A rule of which the package has neither the state nor the status is still published. The import doesn't unpublish a rule that an earlier import published.

### 13. Plug-ins and flows run on state changes despite `--bypass-plugins` and `--bypass-flows`

**Affected:** `data import` and `data copy` in PPDS CLI 1.0.0-beta.14 through 2.0.2, and `BypassCustomPlugins` and `BypassPowerAutomateFlows` in PPDS.Migration 1.0.0-beta.8 through 2.0.2. Earlier versions have no separate step for the state.

The import writes a record first and closes, wins, cancels or deactivates it with a second request. Only the first request carries the bypass options. So your own plug-ins and flows that react to the state change can run once for each such record.

**Am I affected?** Only if you used one of these options, the source had records that are not active, and the target has plug-ins or flows that react to closing or deactivating a record of that table.

**What to check:** what such a plug-in or flow does, for example mails to customers or records that it creates, at the time of the import. The run history of the flow shows its runs. `ppds plugin-traces list` shows those of a plug-in, if tracing was on and the traces are still there.

**In 2.1.0,** the second request carries the same options. Setting the status reason of active records (section 10) does too.

### 14. Values of columns named in another case are lost

**Affected:** `ppds data load` in PPDS CLI 1.0.0-beta.7 through 2.0.2, and `ppds data import` in PPDS CLI and PPDS.Migration 1.0.0-beta.1 through 2.0.2.

The name of a column in Dataverse is lower case. PPDS accepted another spelling, such as `new_Name` for `new_name`, and sent it as you wrote it. Dataverse drops such a value without an error. The record is written, the column stays as it was or empty, and PPDS reports success.

- **`data load`:** it happens to a column whose `"field"` in the mapping file has a capital letter. Headers in the CSV file that PPDS matches itself are not affected. A dry run doesn't show it.
- **`data load --key`:** with a capital letter in the key, the dry run passes and the load fails with an error. No value is lost without a word.
- **`data import`:** it can happen to a field whose name in the package has a capital letter, for example because the package was edited by hand or made by another tool.

**What to check:** look for capital letters in each `"field"` of your mapping files, and in the `name` of each `<field>` in `data.xml` of your packages. For each one you find, count the records in which the column is empty, for example:

`ppds query sql "SELECT COUNT(*) AS records FROM new_project WHERE new_name IS NULL"`

A record that existed before can also have kept its old value, so compare a few with the file.

**In 2.1.0,** PPDS sends the right name in all these places. Loading the same file again fills the columns.

### 15. `data import` doesn't move dates that the whole package marks as relative

**Affected:** PPDS CLI and PPDS.Migration 1.0.0-beta.1 through 2.0.2. Before CLI 1.0.0-beta.14 and PPDS.Migration 1.0.0-beta.8, relative dates on a single column were not moved either.

The Configuration Migration Tool can mark the dates of a whole package as relative, so that they move forward by the time since the export. PPDS read this setting only on single columns. It wrote the dates of such a package as they were at the export, and reported success. `data export` with such a schema also left the setting out of the new package.

**Am I affected?** Only if `data_schema.xml` in your package has a `dateMode` other than `absolute` on the `<entities>` element. This is typical of demo data.

**What to check:** compare the dates in the target with `data.xml` in the package. If they are the same, they were not moved.

**In 2.1.0,** date columns without their own `dateMode` take the one of the package. A value that can't be read is refused (see [below](#what-is-refused-from-210)), and so is a package with relative dates that doesn't say when it was exported.

### 16. Files exported by a program lose their names

**Affected:** programs that use PPDS.Migration 1.0.0-beta.8 through 2.0.2 with `IncludeFileData`. No PPDS command, panel or MCP tool sets this option.

The export names every file after its column, such as `new_contract.bin`, and an import uploads it under that name. The content is right, but the original name is not in the package.

**What to check:** files in the target whose name is the name of the column with `.bin`. The right name is in the source environment.

**In 2.1.0,** the package keeps the name. To repair the names, export and import again.

### 17. A command in the Profiles view of VS Code acts on another profile

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2. The 0.5.0 pre-release has no release tag to check. What VS Code before 1.116 does with such rows was not checked; from 1.0.0 the extension needs 1.116.

If two profiles use the same account, sign-in method and cloud, for example one for Dev and one for Test, their rows share an ID. A command on the first row then gets the other profile: **Select Profile**, **Rename Profile**, **Delete Profile** and **Invalidate Tokens** on Dev act on Test. The environments listed under the first row are also those of the other profile.

**Am I affected?** Only if you have two such profiles and used the Profiles view.

**What to check:** run `ppds auth list`. Is a profile missing or renamed, or is another one active than you chose? If the wrong one was active, look in its environment for changes that you meant for the other.

**In 2.1.0,** every profile has its own ID, and a command acts on the row you clicked.

### 18. Editing a Yes/No environment variable in VS Code can switch it off

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2. The 0.5.0 pre-release has no release tag to check.

Dataverse stores a Yes/No variable as `yes` or `no`, but **Edit Value** in the Environment Variables panel understood only `true`. A variable that was `yes` opened as `false`, and **Save** then wrote `false`. A variable without a value of its own also opened as `false`, even if its default is `yes`.

**Am I affected?** Only if you opened **Edit Value** for a Yes/No variable and chose **Save** without setting it to `true`.

**What to check:** run `ppds environment-variables list` and look for variables of type `Boolean` with the value `true` or `false`. Those words come from this form or were typed by someone; Power Apps writes `yes` or `no`. Correct a value with `ppds environment-variables set <name> yes`. Also replace a `true` that is meant as `yes`: whether every app and flow understands `true` was not checked.

**In 2.1.0,** the form reads `yes`, `no`, `true` and `false` and saves `yes` or `no`. If there is no value, or another one, it asks you to choose.

### 19. FetchXML converted to SQL in VS Code returns other rows

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2, in the Data Explorer and in notebooks. The 0.5.0 pre-release has no release tag to check.

This fault writes no data, but the converted query shows wrong results. When you switch a query from FetchXML to SQL:

- A filter inside another filter loses its own "and" or "or". "Active and (Oslo or Bergen)" becomes "active and Oslo and Bergen", which returns nothing.
- Conditions after a nested filter are left out, and so is every filter after the first one.
- The filter of a joined table is put on the main table.
- `count` is left out, and `&amp;` in a value is not converted to `&`.

Nothing said so, except for a note about `count` in notebooks that was wrong.

**Am I affected?** Only if you converted a query with a nested filter, several filters, a filter on a joined table, `count` or such a value. A single filter with only "and" or only "or" is converted correctly.

**What to check:** the SQL queries and notebooks that you made this way, and lists or decisions based on their results. Compare the `WHERE` part with the original FetchXML, or run both and compare the number of rows.

**In 2.1.0,** nested and several filters are converted as they are. A warning names what can't be converted, such as a filter on a joined table.

### 20. `data import` and `data copy` don't set the state of active quotes and of submitted or invoiced orders

**Affected:** PPDS CLI 1.0.0-beta.14 through 2.0.2, and PPDS.Migration 1.0.0-beta.8 through 2.0.2. Earlier versions send the state with the record; what Dataverse makes of it there was not checked.

The import writes a record without its state and sets the state afterwards. For these states it did nothing, and it reported success:

- A quote that is active in the source arrives as a draft, which can still be edited.
- An order that is submitted or invoiced in the source arrives as an active order.

A record that was already in the target keeps the state it had there.

**Am I affected?** Only if you imported the tables `quote` or `salesorder` of Dynamics 365 Sales with such records.

**What to check:** count the states in the source and the target. For quotes, 0 is a draft and 1 is active. For orders, 0 is active, 1 is submitted and 4 is invoiced.

`ppds query sql "SELECT statecode, COUNT(*) AS records FROM quote GROUP BY statecode"`

`ppds query sql "SELECT statecode, COUNT(*) AS records FROM salesorder GROUP BY statecode"`

**In 2.1.0,** the import still doesn't set these states. It now warns, once per table, how many of the written records this concerns (`STATE_NOT_SET` in the JSON output). Activate the quotes in Dynamics 365 Sales. Whether an imported order can be set to submitted or invoiced afterwards was not checked.

### 21. `data import` and `data copy` update records that the package says not to update

**Affected:** PPDS CLI and PPDS.Migration 1.0.0-beta.1 through 2.0.2. The changelog of 2.0.0 says that the setting is ignored, but no command said so.

The Configuration Migration Tool can mark a table "Do not update existing records". PPDS ignored this setting. It wrote the values of the package over the records that were already in the target, for example over settings that a customer had changed, and reported success.

**Am I affected?** Only if an `<entity>` in the `data_schema.xml` of your package, or in the schema file that you gave to `data copy`, has `skipupdate="true"`, and you didn't import with `--mode Create`. `data export` up to 2.0.2 leaves the setting out of the package it writes, so look in the schema file that you gave it too.

**What to check:** in the target, list the records of such a table that existed before the import and were changed since. For example, for a table `new_setting` and an import on 15 January 2026:

`ppds query sql "SELECT new_name, createdon, modifiedon FROM new_setting WHERE createdon < '2026-01-15' AND modifiedon >= '2026-01-15'"`

PPDS doesn't keep the old values. They are in the audit history, if auditing was on for the table, or in a backup.

**In 2.1.0,** the import still updates these records. It now warns before the first write and names the tables (`SKIP_UPDATE_IGNORED` in the JSON output), and `data export` keeps the setting. The import doesn't wait for an answer after the warning, so look at the package first.

### 22. `data load --generate-mapping` picks one of several columns with the same display name

**Affected:** PPDS CLI 1.0.0-beta.7 through 2.0.2.

If a header of the CSV file is the display name of several columns, such as an old and a new column that are both called "Phone", the generated mapping file names the first one that Dataverse lists and calls it `auto-matched`. A load with this mapping writes the values into that column. A load without a mapping file doesn't do this, because it never matches display names.

**Am I affected?** Only if you generated a mapping file for a table with such columns, and loaded with it without correcting the entry. A header that is the logical name of a column is mapped correctly.

**What to check:** in your mapping files, compare the `"field"` of each `auto-matched` entry with the column you meant. `ppds metadata attributes <table>` lists the columns with their display names.

**In 2.1.0,** such a header gets `needs-configuration`, and the entry names the columns to choose from. Existing mapping files stay as they are: correct them, or generate them again. Loading again fills the right column but doesn't clear the wrong one.

### 23. `data schema` ignores a misspelled column name

**Affected:** `--exclude-attributes` and `--include-attributes` in PPDS CLI 1.0.0-beta.1 through 2.0.2, and `ExcludeAttributes` and `IncludeAttributes` of the schema generator in PPDS.Migration 1.0.0-beta.1 through 2.0.2.

A name that no table has was ignored without a word. With `--exclude-attributes new_slary`, the column `new_salary` stays in the schema. `data export`, `data import` and `data copy` with that schema then carry its values into the package and the target, although you meant to keep them out. A misspelled name in `--include-attributes` has the opposite effect: the column is missing.

**Am I affected?** Only if you used one of these options with a name that isn't the logical name of a column, for example a typing error or a display name.

**What to check:** look for the columns you excluded in the schema file and in `data_schema.xml` of the packages made with it. They must not be there as a `<field>`. If one is, its values are in the package and perhaps in the target. Clear them there, and delete or replace the packages that hold them. After `--include-attributes`, look for the columns that are missing.

**In 2.1.0,** a warning names each name that no given table has. The schema is still written, so read the warning before you export. If one of the tables could not be read, this warning is left out, because that table could be the one with the column.

### 24. `data schema` leaves out file columns without a word

**Affected:** PPDS CLI and the schema generator in PPDS.Migration 1.0.0-beta.1 through 2.0.2.

A schema made with `data schema` has no file columns, not even one that you name in `--include-attributes`, and nothing said so. An export, import or copy with that schema reports success, but the files are not in the package and not in the target.

**Am I affected?** Only if a table you migrated has a column of the type File. Images are another case: from 2.0.0, a warning names them. Attachments of notes are not file columns.

**What to check:** run `ppds metadata attributes <table> --output-format json` and look for columns with the `attributeTypeName` `FileType`. If there are any, open some records in the target and compare them with the source. The files are still in the source environment. Copy them before you delete or reset it.

**In 2.1.0,** a warning says how many file columns are left out and names them. PPDS commands still don't migrate the files.

### 25. `forms` commands change a form in another way than you asked

**Affected:** PPDS CLI 1.2.0 through 2.0.2, and the 1.2.0 release candidates. For `move-field`, only 2.0.0 through 2.0.2 and the 2.0.0 release candidates, because earlier versions don't have it. The option `--section` of `remove-field` came with 1.2.0-rc.6.

- **`forms update-tab --columns`** with the number of columns that the tab already has moved all its sections into the first column and made all columns equally wide. This happens, for example, when a script runs a second time.
- **`forms add-field`** gave every currency and decimal column a control ID that is not in Microsoft's list of form controls. Dataverse accepts it. What the form shows for it was not checked.
- **`forms remove-field --section`** could remove a quick view form instead of the lookup that it follows, because both carry the name of the column. This happens if the quick view form comes first in the section, or if the lookup isn't in it. In the same way, **`forms move-field`** moved the quick view form if the section you named had only that.
- **`forms add-section`** added the right section but could report the ID of another one: the last section on the form. This happens if other tabs or tab columns with sections follow. From 2.0.0, `--section` takes an ID, so a script that used the reported one changed or removed that other section.

**What to check:**

- Open the forms you changed with `update-tab --columns`, `remove-field --section` or `move-field` in the form designer. Are the sections in the right columns, and are the quick view forms still there?
- Look for the wrong control IDs in the form: `ppds forms get --entity <table> --form <name> --raw`, and search the output for `533B9108-5A8B-42cb-BD37-52D1B8E7C741` (currency) and `C3EFE0C3-0EC6-42be-8349-CBD9079C5A6F` (decimal).
- If a script uses the `sectionId` that `add-section` returned, check the last section of these forms.

**In 2.1.0,** these commands no longer do this. For `update-tab`, the same number changes nothing, but another number still moves all sections into the first column. Without `--section`, `remove-field` still removes the lookup and its quick view form together, as before. Forms that were changed before stay as they are. To repair a currency or decimal field, remove it with `forms remove-field --section` and add it again with `forms add-field`. Put moved sections and removed quick view forms back in the form designer.

### 26. Editing a text environment variable in VS Code joins its lines

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2. The 0.5.0 pre-release has no release tag to check.

**Edit Value** in the Environment Variables panel showed a text value in a one-line input. A value with several lines opened as one line, and **Save** wrote it back that way, whether or not you changed anything else.

**Am I affected?** Only if you opened **Edit Value** for a text variable whose value had line breaks and chose **Save**. JSON variables had a text area and are not affected.

**What to check:** look at text variables that are meant to hold several lines, such as a list of addresses, with `ppds environment-variables get <name>`, and set them again if the lines are gone.

**In 2.1.0,** the form uses a text area for text values, as for JSON.

### 27. "Open in Notebook" in VS Code doesn't keep the Data Explorer's environment

**Affected:** PPDS for VS Code 0.7.0 through 2.0.2. The 0.5.0 pre-release has no release tag to check.

The notebook that **Open in Notebook** makes from the Data Explorer isn't bound to the Data Explorer's environment. In 2.0.0 to 2.0.2, and in the pre-releases 1.9.0 to 1.9.2, it runs on the profile's default environment; in 0.7.0 to 1.6.3 on the environment last used in a notebook. 2.0.0 to 2.0.2 and those pre-releases only read, and name the environment above each result. In 0.7.0 to 1.6.3, SQL in a notebook could also write there. The notebook button in **Query History** made an unbound notebook in the same way. In 2.0.0 to 2.0.2 and those pre-releases, the history lists only the queries of the profile's default environment, so that notebook ran on the query's own environment unless the default was changed afterwards.

**Am I affected?** Only if the Data Explorer was on another environment than the one the notebook ran on.

**What to check:** results that came from such notebooks and, in 0.7.0 to 1.6.3, changes that they made. Were they from the environment you meant?

**In 2.1.0,** the notebook is bound to the environment of the Data Explorer, and a notebook opened from **Query History** to the environment the query ran on, so it stays there when the default changes later.

### 28. Lists that were incomplete or wrong

**Affected:** `ppds solutions components` in PPDS CLI 1.0.0-beta.10 through 2.0.2, and the Solutions panel in PPDS for VS Code 0.7.0 through 2.0.2. The other lists below are affected up to 2.0.2 too, each from the version it names. For VS Code, the 0.5.0 pre-release has no release tag to check.

`solutions components` stopped at 5,000 components and gave that as the total, so whole types of components could be missing. The same read, with the same limit, is behind the Solutions panel, the MCP tool `ppds_solutions_components` (PPDS.Mcp 1.0.0-beta.2 through 2.0.2) and `webresources list --solution` (the option exists since CLI 1.0.0-beta.14; that it had the limit was checked in 2.0.2 only). These commands and panels also showed something that is not true:

- **`model-driven-app list` and `get`** (since CLI 1.2.0) counted only the first 5,000 app components they read. The counts could be too low, or 0.
- **`forms get`** (since CLI 1.2.0) reported 11, 111 or 1111 columns for a section with two, three or four.
- **`metadata attributes` and `metadata entity` with `--output-format json`** (since CLI 1.0.0-beta.7) gave `isDefault` as `false` for every option of a choice column, also for the default. They take it from `IMetadataQueryService` in the PPDS.Dataverse library (`IsDefault`, PPDS.Dataverse 1.0.0-beta.3 through 2.0.2), so a program that uses the library saw the same.
- **`schema compare --data`** (since CLI 1.2.0) reported errors even against the environment that the package came from.
- **`views get`** (since CLI 1.2.0) showed only the first filter of a view and didn't say that there were more.
- **Plugins panel** (since VS Code 0.7.0): an assembly was missing, together with its steps, if it had the same name as one inside a package.
- **Metadata Browser** (since VS Code 0.7.0) showed "CHOICES (0)" when the global choices could not be read.
- **Analyze in Connection References** (since VS Code 0.7.0) counted the links between references and flows, not the references and flows themselves. A reference that three flows use counted three times.

None of this wrote anything to Dataverse.

**What to check:** decisions and scripts that relied on such a list. Look again at:

- solutions with exactly 5,000 components in the list, for example if you compared two environments or looked for something that is missing;
- apps that seemed to have few components or none, and views that seemed to have only one filter;
- scripts that read the column count of a section or `isDefault`;
- packages that you changed or held back because `schema compare --data` reported errors;
- plug-in assemblies, global choices, connection references and flows that you took for missing, or counted, with these panels.

**In 2.1.0,** the lists and counts are complete and right, also in the MCP tool, in `webresources list --solution` and in the library. If the global choices can't be read, the Metadata Browser says so and why.

### 29. A created record gets a column's default where the source has no value

**Affected:** `data import` and `data copy` in PPDS CLI and PPDS.Migration 1.0.0-beta.1 through 2.0.2, and `data load` in PPDS CLI 1.0.0-beta.7 through 2.0.2. Seen in Dataverse with 2.0.2; the earlier versions were not tried.

A choice or yes/no column that is empty in the source arrives with the column's default when the import creates the record. The package can't hold an empty value: the record in the file just has no such field, and Dataverse fills the default on a create. `data load` skips an empty cell, with the same result. Both report success. A record that already exists in the target keeps what it has.

**Am I affected?** Only for records that an import, a copy or a load created, in choice columns that have a default and in yes/no columns, where the source has no value.

**What to check:** compare such columns between source and target for the records you migrated, for example with `ppds query sql` on both sides, counting records per value. Clear a value that should be empty with `ppds data update --set "<column>=null"`, together with `--id` or `--filter` for the records to clear.

**In 2.1.0,** this is **not fixed**. Import, copy and load warn, one line per table with the number of records and the names of the columns (`DEFAULT_ON_CREATE` in the JSON output of import and copy). What is written is the same as before.

**From 2.1.1,** `data import` and `data copy` keep such a column empty in a record they create ([#2649](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2649)). For `data import`, export again with 2.1.1 or later: only such a file says which columns are empty. Files from an earlier version or from Microsoft's Configuration Migration Tool import as in 2.1.0, with the warning, and so do columns with column security. `data load` still gives a new record the default for an empty cell, with a warning. Records that an earlier version created stay as they are, so check them as described above.

### 30. A FetchXML query sorted by a choice column loses rows after the first page

**Affected:** `ppds query fetch` in PPDS CLI 1.0.0-beta.7 through 2.0.2 when you read a later page with `--page` and `--paging-cookie`, the Data Explorer in PPDS for VS Code up to 2.0.2 (**Load More** and export), the MCP tool `ppds_query_fetch` when the FetchXML has its own `page` and `paging-cookie` (the tool has no page option), and `IQueryExecutor` in PPDS.Dataverse up to 2.0.2. The fault was seen in Dataverse itself, with FetchXML sent page by page as these versions send it; the released versions were not each tried.

When a FetchXML query is sorted by a choice column in which some values have no label, or has `useraworderby`, Dataverse leaves rows out between the pages and still says that no more follow. In one case 22,301 of 26,771 rows came back, without a sign that any were missing. With `useraworderby`, some rows also came twice. A second order by the id does not help. PPDS passed the paging cookie on as Dataverse gave it, so the result looked complete. A query whose result fits on one page is not affected. For a query that links a table to its many side, see section 31.

**Am I affected?** Only if you read more than one page of a FetchXML query that is sorted by a choice column or has `useraworderby`, and relied on the result being complete. A page has 5,000 rows, or as many as you set with `count`. In the Data Explorer, every **Load More** reads a new page, by default of 100 rows; an export reads pages of 5,000. On the command line you are affected only if you gave `--paging-cookie`.

**What to check:** run the query again without that order, or count the rows with an aggregate query, and compare the number.

**In 2.1.0,** such a query is read by the page number, without the cookie, which returns every row. A cookie that you give, or that stands in the FetchXML, is not sent for it, and the result shows none: read the next page with `--page` alone. If Dataverse refuses a page that way, the command fails and says so.

### 31. A FetchXML query from a table to its many side loses rows after the first page

**Affected:** the same as in section 30: `ppds query fetch` in PPDS CLI 1.0.0-beta.7 through 2.0.2 when you read a later page, the Data Explorer in PPDS for VS Code up to 2.0.2 (**Load More** and export), the MCP tool `ppds_query_fetch` when the FetchXML has its own `page`, and `IQueryExecutor` in PPDS.Dataverse up to 2.0.2. The fault was seen in Dataverse itself, with FetchXML sent page by page as these versions send it; the released versions were not each tried.

When a FetchXML query starts from one table and links to a table that has several rows for each of its rows, such as solutions with their components or messages with their steps, Dataverse leaves rows out between the pages, also when the query has an order of its own, and still says that no more follow. Seen: 5,000 of 26,769 rows for solutions with their components, and 23,935 of 25,650 for messages with their steps. PPDS sent such a query as it was written, so the result looked complete. A `distinct` query with such a link loses rows the same way when an id is among its columns, also if it is only the main table's (seen: 23,935 of 25,650, and 1,804 of 2,688). A query written from the other side (components with their solution), a query of one page, a grouped query and a link of the type `exists` are not affected.

**Am I affected?** Only if you read more than one page of a FetchXML query with such a link and relied on the result being complete. What a page is, section 30 says. Or if you read 50,000 rows of a FetchXML query that is sorted by a column of any linked table, also in a query from the other side.

**What to check:** run the query again from the side of the linked table, or count the rows with an aggregate query, and compare the number. A FetchXML result of exactly 50,000 rows that is sorted by a column of a linked table may have been cut. Count its rows with `SELECT COUNT(*)` in `ppds query sql`, because a FetchXML aggregate query fails above 50,000 rows, or run the query from the table with the many rows, sorted only by that table's own columns.

**In 2.1.0,** PPDS adds the id of the linked rows as the last order of the query, after all of your own orders, so the rows come in the same order as before wherever your orders decide it. Dataverse then returns every row once, up to 50,000 rows (see below). It gives no paging cookie for such a query, so read the next page with `--page` alone; a cookie that you give anyway, or that stands in the FetchXML, is not sent. This was checked in Dataverse for inner, outer and natural links, nested links, links side by side and many-to-many links.

- A `distinct` query with such a link is read by the page number without the cookie. It gets the added order only for a link whose id is among its columns, because the order would otherwise change which rows count as different.
- A `distinct` query with such a link that has no order and doesn't return the linked table's id needs an `order` from you, because its rows could otherwise repeat or be missing. Without one, an export of more than one page is refused, and **Load More** is not offered; the status line says to add an order. `query fetch --page` still reads the page and refuses nothing.
- If your account may not read the description of a linked table, the first page comes as before and a later page is refused with a message that says so.
- `query fetch --paging-cookie` without `--page` is refused, because Dataverse answered it with the first page again.
- Dataverse reads at most 50,000 rows of a query that is sorted by a column of a linked table. A query from a table to its many side is now always one, because PPDS sorts it by the linked rows' id. Up to 2.0.2, a query that you had sorted by such a column yourself ended at row 50,000 as if that were all. In 2.1.0, the page that reaches row 50,000 says that more records may follow, and the page after it fails with a message that rows may be missing. The export of the Data Explorer fails with that message. A result of exactly 50,000 rows can't be told from a cut one and is treated the same. To read all rows, start the query from the table with the many rows (components with their solution, not solutions with their components) and sort only by that table's own columns, or narrow the query with a filter.

The refusals of the `distinct` query, of `--paging-cookie` without `--page` and past row 50,000 are also listed under [what is refused](#what-is-refused-from-210).

## What is refused from 2.1.0

Seventeen fixes refuse an input that was accepted before, because the result was wrong: five from the sections above (1, 4, 5, 6 for the MCP server, and 7), and twelve that are listed here for the first time or in more detail. They ship in a minor release as data-safety fixes under [docs/VERSIONING.md 3.4](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

- **CLI:** the command writes nothing, and the message says what to give instead. It ends with exit code 3, except for two refusals of the `views` filter commands that end with exit code 10, and the one past row 50,000 that ends with exit code 2 (see below).
- **MCP server:** the server starts without a profile, and every tool that needs one answers with an error that names the index to use for each of the two profiles.
- **PPDS.Dataverse:** `IMetadataQueryService.GetRelationshipsAsync` throws an `ArgumentException`, and `IQueryExecutor.ExecuteFetchXmlAllPagesAsync` throws a `QueryExecutionException` for the `distinct` query described below. For a query cut at 50,000 rows, `ExecuteFetchXmlAsync` throws it too.
- **PPDS for VS Code:** the export of the `distinct` query described below fails with an error that asks for an order. **Load More** is not offered for it, and the status line says "more available; add an order to the query to load more". The export of a query that Dataverse cuts at 50,000 rows fails and writes nothing.
- **PPDS.Migration:** the schema reader throws a `SchemaAttributeException` for a `dateMode` of the whole file that can't be read.

### Refusals in other commands

- **`views set-filter` and `clear-filter`:** on a Quick Find view, CLI 1.2.0 to 2.0.2 replaced or removed the first filter, whatever it was, so the find columns or the active-only filter could be deleted. They now change only filters of the same kind. Where that is not possible they refuse; use `views set-fetchxml` there:
  - Find columns are nested in an ordinary filter of the view, or, for `set-filter` with find columns, sit on a related table: `View.FilterKindsMixed`, exit code 10.
  - Find columns are given for a view that isn't a Quick Find view: `View.NotQuickFind`, exit code 10.
  - The filter file itself nests find columns in an ordinary filter: `Validation.InvalidValue`, exit code 3.

  To see whether an earlier run damaged a view, look for two filters with `isquickfindfields="1"`, or none, in `views get --raw`.
- **`data import` (and the schema reader in PPDS.Migration):** refuses a schema whose `<entities>` element has a `dateMode` that can't be read, with exit code 3. Before, the file-wide date mode was ignored altogether, also a valid one, so relative dates were written unmoved (section 15). Correct the value or remove it. A package whose file-wide date mode is relative, but that has no usable export time, is refused too, as it already was for a date mode on a column.
- **`data load --key`:** refuses a file in which two rows have the same key, before it writes anything, with exit code 3. The message names the key columns and both rows, not the key. In CLI 1.0.0-beta.7 to 2.0.2, both rows were reported as loaded and either could win.
- **`forms add-section` and `update-section`:** refuse `--columns` outside 1 to 4, with exit code 3. Sections written with 1.2.0 to 2.0.2 have the column count in a form Dataverse doesn't write itself; run `forms update-section --columns` again to repair them.
- **`views add-column --via-relationship`:** refuses a lookup that can point to several tables until you name one with `--related-entity`, with exit code 3. CLI 1.2.0 to 2.0.2 joined the first table, and the column stayed empty for the others.
- **`metadata entity add-statusreason --state`:** takes the table's own states and refuses a name the table doesn't have, with exit code 3. In CLI 1.2.0 to 2.0.2, `Active` meant state 0 on every table, so on a quote the reason went under Draft. Check status reasons added to quotes, cases, opportunities and orders with these versions.
- **`custom-apis update --is-function`:** refuses a value other than the registered one, with exit code 3. CLI 1.0.0-beta.14 to 2.0.2 reported success, and Dataverse kept the old value.
- **`metadata attribute create --default-value`:** refuses a default for a column type that keeps none, before anything is written, with exit code 3. Only Choice and Boolean columns take one. CLI 1.0.0-beta.14 to 2.0.2 reported success, and the column had no default: Dataverse drops it for a multi-select choice, and for the other types it was never sent. Check columns that you made with `--default-value`: only Choice and Boolean columns have the default.
- **`query fetch --paging-cookie` without `--page`:** refused with exit code 3, before anything is sent. CLI 1.0.0-beta.7 to 2.0.2 sent it as page 1, and Dataverse returned the first page again without a word, or, for a query sorted by a choice column, went on and left rows out. A script that paged this way read the first page over and over, or an incomplete result. Give `--page` with the number of the page you want.
- **A `distinct` FetchXML query that links a table to its many side and has no `order`:** if it has more than one page, the export of the Data Explorer, and `IQueryExecutor.ExecuteFetchXmlAllPagesAsync` in your own programs, refuse it and ask for an order, and **Load More** is not offered. This is new where Dataverse gave it a paging cookie before (for instance when it returns only the main table's id). Up to 2.0.2 such a query could lose rows between the pages (section 31). Add an `order` to the FetchXML. Nothing is refused where the query returns the linked table's id: PPDS adds the order itself there.
- **A FetchXML query sorted by a column of a linked table, read past row 50,000:** `query fetch --page` for an empty page that starts after row 50,000 fails with exit code 2, the export of the Data Explorer fails, the MCP tool `ppds_query_fetch` fails when the FetchXML has its own `page` there, and `IQueryExecutor.ExecuteFetchXmlAsync` and `ExecuteFetchXmlAllPagesAsync` throw a `QueryExecutionException`. Before, Dataverse's cut at 50,000 rows looked like the end of a complete result. Start the query from the table with the many rows and sort only by that table's own columns, or narrow it with a filter.
- **Maker links (`url` of `solutions`, `environment-variables`, `import-jobs`):** when no environment ID is saved with the profile, 2.1.0 asks the environment for it. Only if the environment reports none either does `url` fail with exit code 3, instead of printing a link to an environment that doesn't exist, as CLI 1.0.0-beta.10 to 2.0.2 did. `get` still succeeds then, but gives no link and says why.

### Other results that scripts can notice

These two refuse nothing, but a command answers differently for the same reason.

- **`forms get`, `find-tab`, `find-section`, `add-subgrid`, `remove-subgrid`:** a lost connection ends with exit code 4 (connection failure) instead of 6 (`Forms.FormNotFound`). A script that treats 6 as "the form does not exist" no longer takes a network fault for it; one that retried on 6 should retry on 4.
- **`metadata entity list-statusreasons` JSON:** `stateLabel` is the table's own label in your language, not always `Active` or `Inactive`. Compare `stateCode` in scripts.

## What to do until you update

- **Environment types:** give `env config` the full address with `https://`, and set entries without it again.
- **Plug-in steps:** if a class has several steps on the same message, table, stage and mode, don't add, remove or edit them with PPDS until you update. Don't run `plugins deploy` or `plugins clean` while they differ between the file and Dataverse. Different names don't help, and neither does leaving out `--clean`.
- **`plugins extract`:** afterwards, set `"enabled": false` again for each step that must stay off, before you deploy.
- **Apps:** give `--app` a unique name that is not the display name of another app.
- **Sub-grids:** give the sub-grid's name, and only if no other sub-grid on the form has that text as its label. If one does, or if you only have a label that several share, remove the sub-grid in the form designer.
- **Profiles:** use `--index` with `auth select` and `auth delete`. For the MCP server, give the index in brackets, such as `--profile [2]`.
- **Relationships:** write `OneToMany`, `ManyToOne` or `ManyToMany`.
- **Web Resources:** choose **Refresh**, which clears the choice, and then click only the rows you want to publish. The tooltip of **Publish** says how many are chosen.
- **Notebooks:** if VS Code says "Could not parse notebook file", don't save. Close the notebook and open the file as text.
- **`auth create`:** for an application, give `--environment` with the full address. If the command fails, create the profile again with the right secret.
- **Status reasons, products and duplicate detection rules:** after `data import` or `data copy`, set the status reasons of active records, publish the active products, and unpublish the rules that must stay off. Or leave `duplicaterule` out of the schema.
- **Bypass options:** before an import with records that are not active, switch off the plug-in steps and flows of the target that react to closing or deactivating them, and switch them on again afterwards.
- **Column names:** write them in lower case in mapping files, in `--key` and in packages.
- **Relative dates:** put `dateMode` on each date column in `data_schema.xml`, not only on `<entities>`. This works from CLI 1.0.0-beta.14.
- **Profiles view:** if two profiles use the same account, use `ppds auth select`, `ppds auth name` and `ppds auth delete` with `--index` instead of the view.
- **Yes/No variables:** use `ppds environment-variables set <name> yes` (or `no`) instead of **Edit Value**.
- **FetchXML to SQL:** run the FetchXML itself, or check the `WHERE` part of the SQL before you use the result.
- **Files exported by a program:** there is no option that keeps the names. Read them from the source environment and set them in your program.
- **Quotes and orders:** after `data import` or `data copy`, activate the quotes that are active in the source in Dynamics 365 Sales, and compare the orders by hand. This stays the same in 2.1.0.
- **"Do not update existing records":** before an import, look for `skipupdate="true"` in `data_schema.xml`. Import such a package with the Configuration Migration Tool. Or set `importMode="skip"` on the `<entity>`, which leaves out the whole table, also its new records. This works from CLI 1.0.0-beta.14, and it stays the same in 2.1.0.
- **Generated mapping files:** check the `"field"` of every entry, also those that say `auto-matched`, before you load.
- **`data schema`:** after every run with `--exclude-attributes` or `--include-attributes`, look in the schema file whether the right columns are there.
- **File columns:** copy the files yourself. This stays the same in 2.1.0.
- **FetchXML sorted by a choice column:** on the command line, read the pages with `--page` alone, without `--paging-cookie`. In the Data Explorer, leave the order out and sort the rows afterwards. To see whether any are missing, count them with an aggregate query.
- **FetchXML from a table to its many side:** if the result has more than one page, write the query from the side of the linked table (components with their solution instead of solutions with their components) and sort only by that table's own columns, or add an order by the linked table's id inside each such link yourself, as its last order. Don't add it to a `distinct` query that doesn't return that id: it changes the result. Never give `--paging-cookie` without `--page`. A result of exactly 50,000 rows may be cut, also with that added order: Dataverse reads no more of a query that is sorted by a linked column.
- **Empty choice and yes/no columns:** after `data import`, `data copy` or `data load`, compare choice columns that have a default, and yes/no columns, between source and target for the records that were created, and clear what should be empty with `ppds data update --set "<column>=null"` and `--id` or `--filter`. 2.1.0 warns but writes the same.
- **Forms:** leave out `--columns` in `forms update-tab` if the number doesn't change. Add currency and decimal columns, and move or remove a lookup that has a quick view form, in the form designer. After `forms add-section`, address the new section by its label, not by the ID that was reported.
- **Text environment variables with several lines:** don't edit them in the Environment Variables panel; use `ppds environment-variables set`, or Power Apps.
- **Open in Notebook:** pick the environment in the notebook before you run it.
- **`solutions components`:** if the total is 5,000, list each component type by itself, for example with `--type 61` for web resources. A type with more than 5,000 components is still cut off.
- **Other lists:** use `forms get --raw` for the columns of a section, `views get --raw` for all filters, `ppds plugins list` for assemblies and `ppds metadata optionsets` for global choices. Look up the default of a choice column in Power Apps. Don't rely on the app component counts, on the errors of `schema compare --data` or on the numbers of **Analyze**.
