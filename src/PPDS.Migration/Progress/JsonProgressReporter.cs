using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Progress reporter that writes JSON lines to a TextWriter.
    /// Used for CLI and VS Code extension integration.
    /// </summary>
    /// <remarks>
    /// Progress is written to the provided TextWriter (typically stderr) to keep
    /// stdout clean for command results, enabling piping without interference.
    /// </remarks>
    internal class JsonProgressReporter : IProgressReporter
    {
        private readonly TextWriter _writer;
        private readonly JsonSerializerOptions _jsonOptions;
        private int _lastReportedProgress;
        private string? _lastEntity;

        /// <inheritdoc />
        public string OperationName { get; set; } = "Operation";

        /// <summary>
        /// Gets or sets the minimum interval between progress reports (in records).
        /// Default is 100 to avoid flooding output.
        /// </summary>
        public int ReportInterval { get; set; } = 100;

        /// <summary>
        /// Initializes a new instance of the <see cref="JsonProgressReporter"/> class.
        /// </summary>
        /// <param name="writer">The text writer to output JSON lines to.</param>
        public JsonProgressReporter(TextWriter writer)
        {
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                WriteIndented = false
            };
        }

        /// <inheritdoc />
        public void Report(ProgressEventArgs args)
        {
            // Throttle reporting to avoid excessive output
            if (!ShouldReport(args))
            {
                return;
            }

            var output = new
            {
                phase = args.Phase.ToString().ToLowerInvariant(),
                entity = args.Entity,
                field = args.Field,
                relationship = args.Relationship,
                tier = args.TierNumber,
                current = args.Current,
                total = args.Total,
                rps = args.RecordsPerSecond.HasValue ? Math.Round(args.RecordsPerSecond.Value, 1) : (double?)null,
                message = args.Message,
                timestamp = args.Timestamp.ToString("O")
            };

            WriteLine(output);
            _lastReportedProgress = args.Current;
            _lastEntity = args.Entity;
        }

        /// <inheritdoc />
        public void Complete(MigrationResult result)
        {
            var unconfirmed = result.UnconfirmedCount;
            var output = new
            {
                phase = "complete",
                operation = OperationName,
                duration = result.Duration.ToString(),
                recordsProcessed = result.RecordsProcessed,
                recordsImported = result.RecordsImported,
                createdCount = result.CreatedCount,
                updatedCount = result.UpdatedCount,
                skippedRecordCount = result.SkippedRecordCount,
                filteredRecordCount = result.FilteredRecordCount,
                relationshipsProcessed = result.M2MCount,
                relationshipsFailed = result.RelationshipsFailed,
                relationshipsSkipped = result.RelationshipsSkipped,
                successCount = result.SuccessCount,
                failureCount = result.FailureCount,
                recordsFailed = result.EntityFailureCount,
                recordsIncomplete = result.RecordsIncomplete,
                emptyTables = result.EmptyTables.Count > 0 ? result.EmptyTables : null,
                skippedTables = result.SkippedTables.Count > 0 ? result.SkippedTables : null,
                unconfirmedCount = unconfirmed > 0 ? (int?)unconfirmed : null,
                guidance = unconfirmed > 0 ? "Verify unconfirmed writes in the target before retrying." : null,
                recordsUnconfirmed = result.RecordsUnconfirmed,
                deferredUpdatesUnconfirmed = result.DeferredUpdatesUnconfirmed,
                notAttemptedCount = result.NotAttemptedCount,
                deferredUpdatesNotAttempted = result.DeferredUpdatesNotAttempted,
                unresolvedLookupFailures = result.UnresolvedLookupFailures,
                unresolvedLookupsSkipped = result.UnresolvedLookupsSkipped,
                rps = Math.Round(result.RecordsPerSecond, 1),
                success = result.Success,
                timestamp = DateTime.UtcNow.ToString("O")
            };

            WriteLine(output);
        }

        /// <inheritdoc />
        public void Error(Exception exception, string? context = null)
        {
            // Redact any potential connection strings in exception messages
            var safeMessage = PPDS.Dataverse.Security.ConnectionStringRedactor.RedactExceptionMessage(exception.Message);

            var failure = exception as ImportFailureException;
            var output = new
            {
                phase = "error",
                message = safeMessage,
                failureCount = failure?.RejectedCount,
                notAttemptedCount = failure?.NotAttemptedCount,
                isUnconfirmed = failure?.Error.IsUnconfirmed == true ? (bool?)true : null,
                unconfirmedCount = failure?.UnconfirmedCount > 0 ? failure.UnconfirmedCount : (int?)null,
                guidance = failure?.UnconfirmedCount > 0 ? "Verify unconfirmed writes in the target before retrying." : null,
                context,
                timestamp = DateTime.UtcNow.ToString("O")
            };

            WriteLine(output);
        }

        /// <inheritdoc />
        public void Reset()
        {
            _lastReportedProgress = 0;
            _lastEntity = null;
        }

        private bool ShouldReport(ProgressEventArgs args)
        {
            // Always report phase changes, completion, and new entities
            if (args.Phase == MigrationPhase.Analyzing ||
                args.Phase == MigrationPhase.Complete ||
                args.Entity != _lastEntity)
            {
                return true;
            }

            // Always report completion of an entity
            if (args.Current == args.Total)
            {
                return true;
            }

            // Throttle intermediate progress
            return args.Current - _lastReportedProgress >= ReportInterval;
        }

        private void WriteLine(object data)
        {
            var json = JsonSerializer.Serialize(data, _jsonOptions);
            _writer.WriteLine(json);
            _writer.Flush();
        }
    }
}
