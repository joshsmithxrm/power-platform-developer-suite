---
title: Upgrade to PPDS 2.0
description: Commands and options that PPDS CLI 2.0 removed or renamed, and what to use instead.
---

# Upgrade to PPDS 2.0

PPDS CLI 2.0 is unreleased. This page lists the commands and options that it removes or renames. The [changelog](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/src/PPDS.Cli/CHANGELOG.md) has every other change.

## Removed and renamed commands and options

A command line that still has one of these is refused before it connects. The message says what to use instead, and the exit code is 3.

<!-- old-spellings:start -->
| Command | Old | What to do |
|---|---|---|
| `ppds` | `interactive` | The terminal UI was removed. Use PPDS for VS Code, or `ppds query` in a terminal. |
| `ppds custom-apis unregister` | `--force` | Use `--cascade` to delete its request parameters and response properties as well. `-f` is now short for `--output-format`. |
| `ppds data-sources unregister` | `--force` | Use `--cascade` to delete its data providers as well. |
| `ppds data delete` | `--limit` | Use `--max-affected`, which works the same: if more records match, nothing is deleted. |
| `ppds data load` | `--force` | Use `--skip-unmapped`, which works the same: columns that match no column of the table are left out. |
| `ppds data update` | `--limit` | Use `--max-affected`, which works the same: if more records match, nothing is updated. |
| `ppds forms` | `reorder-fields` | Use `forms reorder-fields-strict` for the order, and `forms add-field`, `forms remove-field` or `forms move-field` to add, remove or move a field. |
| `ppds model-driven-apps add-copilot` | `--force` | Use `--ignore-eligibility` to add the Copilot to an app that is reported as unsupported. |
| `ppds plugins download assembly` | `--force` | Use `--overwrite` to replace the file. `-f` is now short for `--output-format`. |
| `ppds plugins download package` | `--force` | Use `--overwrite` to replace the file. `-f` is now short for `--output-format`. |
| `ppds plugins extract` | `--force` | Use `--overwrite` to replace the file instead of merging into it. `-f` is now short for `--output-format`. |
| `ppds plugins register image` | `--solution`, `-s` | Leave it out: an image is in the solution of its step. |
| `ppds plugins register type` | `--solution`, `-s` | Give `--solution` to `plugins register assembly`: a plug-in type is in the solution of its assembly. |
| `ppds plugins unregister` | `--force` | Use `--cascade` to delete everything registered under it as well. `-f` is now short for `--output-format`. |
| `ppds query` | `explain` | Dataverse runs the SQL itself, so there is no plan to show. Run it with `query sql`. |
| `ppds query sql` | `--tds` | Leave it out: SQL always runs this way. |
| `ppds query sql` | `--show-fetchxml`, `--explain` | Leave it out: SQL is not translated to FetchXML any more. |
| `ppds query sql` | `--confirm`, `--dry-run` | Leave it out: SQL only reads. To change records, use `data update` or `data delete`. |
| `ppds query sql` | `--no-limit` | Use `--top` with the number of rows you need. |
| `ppds query sql` | `--page`, `--paging-cookie` | Use `--top` with the number of rows you need, or `query fetch` to read page by page. |
| `ppds service-endpoints unregister` | `--force` | Use `--cascade` to delete the steps that use it as well. `-f` is now short for `--output-format`. |
| `ppds webresources pull` | `--force` | Use `--overwrite` to replace files that you have edited since the last pull. |
| `ppds webresources push` | `--force` | It turned off two different checks. Use `--overwrite-conflicts` to push over changes made on the server since the last pull, and `--allow-other-environment` to push a folder pulled from another environment; give both only if you mean both. |
<!-- old-spellings:end -->
