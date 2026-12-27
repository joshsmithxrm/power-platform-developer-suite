# Data migration

Why `PPDS.Migration` imports data in the order it does. The code is in
[`src/PPDS.Migration`](../../src/PPDS.Migration); the import is led by
[`TieredImporter`](../../src/PPDS.Migration/Import/TieredImporter.cs).

## The order of an import

| Phase | What it does | Why here |
|---|---|---|
| 1. Records | Writes the tables in tiers, so that a record is written after the records it needs | A lookup must point at something that exists |
| 2. Deferred lookups | Fills in lookups that had to wait, such as two tables that point at each other | All records now exist |
| Files | Uploads file columns | A closed or inactive record refuses uploads |
| Status reasons | Gives active records the status reason they have in the file | Only a record that exists says which reasons it takes |
| 3. States | Closes, wins, cancels or deactivates records | Must come after everything that edits a record |
| After import | Runs handlers that need finished records, such as publishing duplicate rules | |
| 4. Many-to-many | Links records to each other | Both sides now exist |

States are a phase of their own because both simpler orders fail. Setting them before the deferred
lookups fails, since closed records are read-only. Setting them at the end of each table fails, since
closing a record can refer to a record from a later table.

## States

Most tables change state with one general request, and
[`StateTransitionProcessor`](../../src/PPDS.Migration/Import/StateTransitionProcessor.cs) sends it for
any table. Dataverse demands special messages for a few, such as `WinOpportunity`, `CloseIncident` and
`QualifyLead`. Those tables have their own handler: opportunity, incident, quote, sales order and
lead. Product has one too, but uses the general request. Tables without a handler are normal, not forgotten.

The phase first reads each record and skips one that is already in the right state, so that an import
can be run again.

**An active record gets its status reason in a step of its own.** The first write leaves the reason out: Dataverse
refuses a reason that does not belong to the state the record has in the target, and with it the whole record. After
the write, [`StatusReasonProcessor`](../../src/PPDS.Migration/Import/StatusReasonProcessor.cs) reads the state and
reason of the active records in bulk, and sends a bulk update with only the reason for those that differ. A refusal
then costs the reason and not the record.

**The import never reactivates a record.** Someone may have closed it in the target on purpose. A record that is active
in the file and not in the target keeps its state and reason, and the warning `INACTIVE_IN_TARGET` counts and names it.

## Handlers

Special treatment for a table goes in a class in
[`Import/Handlers`](../../src/PPDS.Migration/Import/Handlers). There are four small interfaces, and a
class implements only the ones it needs:

| Interface | Question it answers |
|---|---|
| `IRecordFilter` | Should this record be left out? |
| `IRecordTransformer` | Must this record change before it is written? |
| `IStateTransitionHandler` | Which state change does this record need? |
| `IPostImportHandler` | Is there work to do once the records are in? |

One large interface would make most handlers implement methods they don't use. Register a new handler
in [`ServiceCollectionExtensions`](../../src/PPDS.Migration/DependencyInjection/ServiceCollectionExtensions.cs),
once per interface. Handlers are not found automatically.

## Lookups

**Only a confirmed write counts.** A lookup to a record in the same import is set only when that
record's write was confirmed. If a failed batch does not say which records it wrote, none counts as
written. Guessing would leave lookups that point at nothing or at the wrong record.

**An unresolved lookup is an error by default.** `SkipUnresolvedLookups` leaves out optional ones and
lists each as a warning. A required lookup is never skipped.

**Records outside the import keep their source ID.** The importer does not search the target by name.
A lookup to a user is the exception: the user mapping replaces it.

## Bulk requests

Some tables, such as team and queue, don't support bulk requests, and Dataverse offers no list we rely
on. `BulkOperationProber` tries one record first. If the table refuses, the import writes its records
one at a time and remembers that for the rest of the run.

## Owners

By default the import runs as the signed-in user. With `--impersonate-owners`, each record is written as
its mapped owner in the target. That needs a user mapping, because user IDs differ between
environments.

**A missing mapping never changes who owns an existing record.** With a user mapping, an owner who is not in
it is left out of the write, unless the file names a default user or sets `useCurrentUserAsDefault="false"`.
Dataverse then gives a new record to the user that writes it, and an existing record keeps its owner. An
upsert does not know beforehand which of the two a record is, so leaving the owner out is the only way to get
both right in one request. With several profiles, the user that writes a new record is any of them. `data import`
treats every other user column the same way: it sends no value, so an existing record keeps its own. A
user that this import wrote is the exception, because that user exists in the target: the column gets it. Only
Dataverse knows whether it fills a required column itself, and whether an upsert creates the record. The import
therefore never refuses such a record itself. If Dataverse does, the import adds to the error which column it left
out, as a possible reason. `data copy` sends the source user in these columns. The import counts both kinds in the warning `USER_MAPPING_FALLBACK`
([#2061](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2061),
[#2521](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2521)).

Impersonation is a setting of the client, not of a request. The importer therefore groups records by
owner and gets a pooled client for each group with `CallerId` set. The pool clears it when the client
returns. Small groups mean smaller batches, so this is slower. Records without a mapped owner are
written as the signed-in user.

## File format

Exports use the format of Microsoft's Configuration Migration Tool (CMT), so that people can move
between the tools and are not locked in to ours. PPDS adds to it: `importMode` for a table, the
`relativeExact` date mode, and the contents of file columns under `files/`. Add to the format only
what other readers can ignore, and never change what an existing part means.

A choices (multi-select) column has the type `optionsetvaluecollection` and a value such as
`[-1,100000000,100000001,-1]`. The list replaces the whole set, `[-1,-1]` clears it, and a record without
the column leaves the target as it is. Never write a value that has no format in the file: the export fails
and names the column (`ArchiveValueCheck`).

**A record says which of its choice and yes/no columns are empty.** Dataverse returns nothing for an empty column, and
fills the column's default when a record is created without a value. The export therefore writes
`<record id="…" emptyFields="new_choice new_flag">`. Microsoft's tool and earlier PPDS versions skip the attribute. An
empty field element would not do: Microsoft's tool cannot read one for a yes/no column. A column with column security is
not marked, because there a missing value can also mean that the user may not see it. On import, a marked column is sent
as empty only in a record that is created, and never clears one that exists. In Upsert mode the import asks which of
these records exist, and sends the others with Create: if one exists after all, Dataverse refuses it, where an upsert
would clear it. That also happens to a record that the user of the import can't see. Before, it was sent as an upsert;
now it is an error, and without `ContinueOnError` the import stops there. A record without the attribute only lacks a value, and the import warns (`DEFAULT_ON_CREATE`)
([#2649](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/2649)).

The schema inside the archive comes from `CmtSchemaWriter`, the same code that writes a schema file, so a
new setting cannot be lost in one of the two. The `timestamp` in `data.xml` is the time of the export.
Relative dates (`dateMode`) move by the time from then until the import starts. `DateShiftPlan` works that
out once for the whole import, and refuses before the first write if the timestamp cannot be used.

## When you change this code

- Refuse before the first write whenever the plan can be checked up front. `ImportPlanGuard` and
  `IdentityConflictGuard` do this. A refused import is easy to fix, and half an import is not.
- Report every record that was not written, and say when the outcome is unknown.
- An error while reporting progress must not hide which records were already written.
