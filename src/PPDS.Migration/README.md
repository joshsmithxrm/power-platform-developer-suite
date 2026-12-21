# PPDS.Migration

High-performance Dataverse data migration engine. A drop-in replacement for CMT (Configuration Migration Tool) with 3-8x performance improvement through parallel operations and modern bulk APIs.

## Installation

```bash
dotnet add package PPDS.Migration
```

## Quick Start

```csharp
using Microsoft.Extensions.DependencyInjection;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.DependencyInjection;
using PPDS.Migration.Export;
using PPDS.Migration.Import;

// Configure services
var services = new ServiceCollection();

services.AddDataverseConnectionPool(options =>
{
    options.Connections.Add(new DataverseConnection("Target", connectionString));
});

services.AddDataverseMigration(options =>
{
    options.Export.DegreeOfParallelism = 8;
    options.Import.BatchSize = 1000;
    options.Import.UseBulkApis = true;
});

var provider = services.BuildServiceProvider();

// Export
var exporter = provider.GetRequiredService<IExporter>();
var exportResult = await exporter.ExportAsync("schema.xml", "data.zip");

// Import
var importer = provider.GetRequiredService<IImporter>();
var importResult = await importer.ImportAsync("data.zip");
```

## Features

### Parallel Export
- All entities exported concurrently (no dependencies during export)
- Configurable degree of parallelism
- FetchXML paging with paging cookie support

### Tiered Import
- Automatic dependency resolution using Tarjan's algorithm
- Entities grouped into tiers based on lookup dependencies
- Entities within a tier processed in parallel

### Circular Reference Handling
- Automatic detection of circular references (e.g., Account ↔ Contact)
- Deferred field processing: import records first with null lookups, then update
- No manual intervention required

### Import reports

Use `SourceRecordCount` for input size and each entity's `RecordCount` for actual attempts. `TiersProcessed` counts finished tiers. An interrupted tier still contributes its settled rows. The error report excludes unconfirmed table and record ID pairs from the retry manifest, even if another input for the same key was rejected. Verify the destination before retrying a submitted write that lost its reply.

| Outcome | Primary writes | Deferred updates |
|---|---|---|
| Confirmed | `RecordsImported` | `RecordsUpdated` |
| Submitted without confirmation | `RecordsUnconfirmed` | `DeferredUpdatesUnconfirmed` |
| Known unexecuted | `RecordsNotAttempted` | `DeferredUpdatesNotAttempted` |

Relationship counts are separate. A cleanup diagnostic can fail the run without converting a successful write into a rejection.

Create an `ImportOutputManager` with a fresh base path for each run. Await the summary before disposing the manager. The constructor resolves the output destinations. The first log or summary call creates the streams. Existing files are preserved.

Set both `OutputManager = output` and `ErrorCallback = output.LogError` on `ImportOptions`. The importer uses `OutputManager` to open the streams after validation and before changing the target. The callback writes individual errors. If you set only the callback, you may discover a file conflict after records have already changed.

A failed progress-log write during import stops new work. Check `ImportResult.Success` and look for `REPORT_INCOMPLETE` in `Warnings`. Completed entities retain their counts and row errors. A failed error-stream callback can throw `IOException` from `ImportAsync` before a result is returned.

To receive partial results on cancellation during import or a broken error stream, implement both `IProgressReporter` and `IProgress<ImportResult>` on the same reporter. Check the receipt for completed work and warnings such as `PLUGIN_REENABLE_FAILED` or `FILE_UPLOAD_FAILED`. After the file phase ends with rejected uploads, `ImportResult.Warnings` carries one `FILE_UPLOAD_FAILED` warning, without file details, whether the import completes or stops later. Cancellation still throws. A receipt can be absent or incomplete. Verify the target before retrying.

After a file upload is rejected, a later failure of your progress reporter (`Report` or `Complete`) or of the progress log is not an import error. The import stops, `ImportAsync` returns a failed result that includes each rejected file once, `Error` receives the exception once, and no extra error row or `ErrorCallback` call is made. A failing association progress update is skipped instead, and the import continues. Cancellation still throws the same exception, and the receipt includes the rejected files. If your own `ErrorCallback` throws for a rejected file, the importer sends the receipt and then rethrows that exception, even when it is this import's own report-write failure.

With or without a rejected file, a write failure of this import's own report is never skipped, swallowed or counted as an error row or failed association. This applies when your reporter, a post-import handler or the plugin re-enable notice hits it. Plugins are re-enabled once. Then a failed error report throws after the receipt, and a failed progress log returns a failed result with `REPORT_INCOMPLETE`. If a report failure, an observer failure or a cancellation stops the association phase, `RelationshipsProcessed` and `RelationshipsFailed` still count the associations already settled. It does not call the callback again. Before, the callback received an extra row, and a one-time callback failure returned a result. `ImportContext.Progress` is always your own reporter object, so handlers, filters and transformers can cast it to your reporter type.

The returned `ImportResult` is authoritative. If this import's report fails inside `Complete` or the last `ErrorCallback` and that code swallows the failure, the result fails with one `REPORT_INCOMPLETE`. This applies even after `Complete` received a successful `MigrationResult`. If the plugin re-enable notice throws a cancellation or an `IOException`, plugins are still re-enabled once. Then, if nothing failed earlier, the same exception takes its usual path. A cancellation is rethrown after the receipt. Any other `IOException` is an import failure, or an observer failure after a rejected file. It never replaces an earlier cancellation or failure. Other notice failures are ignored, as before. If this import's report failure or a cancellation stops the deferred-field phase, `RecordsUpdated` counts only confirmed updates. A bulk call is confirmed when it returns, and an individual update when it succeeds. An interrupted bulk call is not counted. With `ContinueOnError`, unresolved lookups found earlier stay in `Errors` and `UnresolvedLookupFailures` once. They are not sent to `ErrorCallback`.

In a strict run (`ContinueOnError = false`), the deferred-field individual fallback has two more stops that keep confirmed updates in `RecordsUpdated`:

- If releasing a client fails ordinarily after its update was confirmed, the phase stops with that exception, as before. The update is not rejected. Every confirmed update stays in the result and the summary. The stop's error row stays in `Errors`, goes to `ErrorCallback` once and is written to the error report. The summary's `recordsFailed` does not count it, because no record failed.
- If an update is rejected and releasing its client then throws a cancellation or this import's own report-write failure, the import stops with the rejection, once. The rejection reaches `IProgressReporter.Error` and `ErrorCallback` once and counts as one failed record. The release's cancellation is not rethrown. A report-write failure still adds `REPORT_INCOMPLETE`. If the error stream has already failed, `ErrorCallback` throws while recording the rejection. That exception is rethrown after the receipt, and the receipt still holds the rejection's row.

With `ContinueOnError`, an ordinary release failure is only logged and an interruption still stops the phase. Any other failure that stops the deferred-field phase before it returns keeps the phase's own outcome (#1945). Nothing is inferred for it, so `RecordsUpdated` is 0. Examples are a strict acquisition or update rejection, with or without an ordinary release failure, a bulk call that throws, and a failing progress observer.

An association progress update can stop the association phase with this import's own report-write failure or with a cancellation your reporter throws. That same exception is now what `ImportAsync` surfaces once every association in flight has finished, whatever `ContinueOnError` says. The handling is the same as when nothing else fails. Before, three later failures could replace it: the client release that ran as it unwound, an ordinary release or acquisition failure from another association, or a cancellation you requested after it. The import then lost its settled association counts and an earlier rejected file, and could add an error row and an extra `ErrorCallback` call. Each client is still released once, and the replacing failure is only logged. If you had already cancelled before that progress update, your cancellation still takes precedence. Without such an interruption, an ordinary release failure stops the import as before (#1945).

The importer claims the manager once after validation. Setup logging is allowed. A second import using the same manager, including a concurrent attempt, fails before the second import can change the target.

Await all producers and the import before calling `WriteSummaryAsync`. If a stream fails or an error line is added during summary preparation, the manager refuses to open the summary. Once the summary opens, public log calls are refused. Pending calls still preparing their entries can lose this race and throw `IOException`. A summary may already exist if its own write or the final progress line fails. Handle I/O failures during import, summary writing and disposal. Check the target before retrying with a fresh base path.

### CMT Compatibility
- Reads CMT schema.xml format
- Produces CMT-compatible data.zip
- Drop-in replacement for existing pipelines

### Security
- Connection strings never logged
- No PII/record data in logs
- Only entity names, counts, and timing information reported

## Architecture

```
Export Flow:
schema.xml → SchemaAnalyzer → ParallelExporter → data.zip
                                    ↓
                            (N parallel workers)

Import Flow:
data.zip → DependencyGraphBuilder → ExecutionPlanBuilder → TieredImporter
                    ↓                       ↓                    ↓
            Tarjan's SCC              Tier ordering       Parallel within tier
                                                                  ↓
                                                          DeferredFieldProcessor
                                                                  ↓
                                                          RelationshipProcessor
```

## Configuration

### ExportOptions

| Option | Default | Description |
|--------|---------|-------------|
| DegreeOfParallelism | CPU * 2 | Maximum concurrent entity exports |
| PageSize | 5000 | Records per API request |

### ImportOptions

| Option | Default | Description |
|--------|---------|-------------|
| BatchSize | 1000 | Records per bulk operation |
| UseBulkApis | true | Use CreateMultiple/UpsertMultiple |
| BypassCustomPluginExecution | false | Skip custom plugins |
| BypassPowerAutomateFlows | false | Skip flows |
| ContinueOnError | true | Continue on individual failures |
| Mode | Upsert | Create, Update, or Upsert |

## Performance

| Scenario | CMT | PPDS.Migration | Improvement |
|----------|-----|----------------|-------------|
| Export 50 entities, 100K records | ~2 hours | ~15 min | 8x |
| Import 50 entities, 100K records | ~4 hours | ~1.5 hours | 2.5x |

## Requirements

- .NET 8.0 or .NET 10.0
- PPDS.Dataverse (connection pooling)

## Related

- [PPDS.Dataverse](https://www.nuget.org/packages/PPDS.Dataverse/) - Connection pooling and bulk operations
- [PPDS.Migration.Cli](https://www.nuget.org/packages/PPDS.Migration.Cli/) - Command-line tool

## License

MIT License
