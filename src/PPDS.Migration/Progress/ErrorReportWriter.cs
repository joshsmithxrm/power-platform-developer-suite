using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PPDS.Migration.Import;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Writes comprehensive error reports for import operations.
    /// </summary>
    internal static class ErrorReportWriter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new TimeSpanConverter() }
        };

        /// <summary>
        /// Writes an error report to the specified file.
        /// </summary>
        /// <param name="filePath">The output file path.</param>
        /// <param name="result">The import result.</param>
        /// <param name="sourceFile">The source data file path.</param>
        /// <param name="targetEnvironment">The target environment URL.</param>
        /// <param name="executionContext">Optional execution context for diagnostic info.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public static async Task WriteAsync(
            string filePath,
            ImportResult result,
            string? sourceFile,
            string? targetEnvironment,
            ImportExecutionContext? executionContext = null,
            CancellationToken cancellationToken = default)
        {
            var report = BuildReport(result, sourceFile, targetEnvironment, executionContext);
            var json = JsonSerializer.Serialize(report, JsonOptions);
            await File.WriteAllTextAsync(filePath, json, cancellationToken);
        }

        /// <summary>
        /// Builds an error report from an import result.
        /// </summary>
        private static ImportErrorReport BuildReport(
            ImportResult result,
            string? sourceFile,
            string? targetEnvironment,
            ImportExecutionContext? executionContext)
        {
            var errors = result.Errors ?? Array.Empty<MigrationError>();
            var patterns = DetectErrorPatterns(errors);
            var recordsUnconfirmed = Math.Max(result.RecordsUnconfirmed,
                errors.Count(e => e.IsUnconfirmed && e.Phase != MigrationPhase.ProcessingDeferredFields));
            var deferredUnconfirmed = Math.Max(result.DeferredUpdatesUnconfirmed,
                errors.Count(e => e.IsUnconfirmed && e.Phase == MigrationPhase.ProcessingDeferredFields));
            var failedOperations = result.StoppedWriteFailureCount ?? errors.Count(e => e.IsRecordFailure);
            var failedRecords = FailedRecordCount.Of(errors);
            var recordsFailed = result.StoppedWriteFailureCount ?? failedRecords.Failed;
            var notAttempted = result.RecordsNotAttempted + result.DeferredUpdatesNotAttempted;

            var report = new ImportErrorReport
            {
                GeneratedAt = DateTime.UtcNow,
                SourceFile = sourceFile,
                TargetEnvironment = targetEnvironment,
                ExecutionContext = executionContext,
                Summary = new ImportErrorSummary
                {
                    // Preserve aggregate write totals while making each phase independently visible.
                    // A sibling may have started a write when another entity stopped the tier.
                    TotalRecords = Math.Max(result.EntityResults?.Sum(entity => entity.RecordCount) ?? 0,
                        result.RecordsImported + result.RecordsUpdated + failedOperations + recordsUnconfirmed + deferredUnconfirmed),
                    SuccessCount = result.RecordsImported + result.RecordsUpdated,
                    FailureCount = recordsFailed + failedRecords.Incomplete,
                    RecordsFailed = recordsFailed,
                    RecordsIncomplete = failedRecords.Incomplete > 0 ? failedRecords.Incomplete : null,
                    NotAttemptedCount = notAttempted > 0 ? notAttempted : null,
                    RecordsImported = result.RecordsImported,
                    RecordsUpdated = result.RecordsUpdated,
                    RecordsUnconfirmed = recordsUnconfirmed > 0 ? recordsUnconfirmed : null,
                    DeferredUpdatesUnconfirmed = deferredUnconfirmed > 0 ? deferredUnconfirmed : null,
                    RecordsNotAttempted = result.RecordsNotAttempted > 0 ? result.RecordsNotAttempted : null,
                    DeferredUpdatesNotAttempted = result.DeferredUpdatesNotAttempted > 0 ? result.DeferredUpdatesNotAttempted : null,
                    RelationshipsSkipped = result.RelationshipsSkipped > 0 ? result.RelationshipsSkipped : null,
                    RelationshipsProcessed = result.RelationshipsProcessed > 0 ? result.RelationshipsProcessed : null,
                    RelationshipsFailed = result.RelationshipsFailed > 0 ? result.RelationshipsFailed : null,
                    Duration = result.Duration,
                    ErrorPatterns = patterns
                }
            };

            // Build per-entity summaries
            var byEntity = errors
                .Where(e => (e.IsRecordFailure || e.IsUnconfirmed) && !string.IsNullOrEmpty(e.EntityLogicalName))
                .GroupBy(e => e.EntityLogicalName!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count());

            foreach (var group in byEntity)
            {
                var entityResult = result.EntityResults?.FirstOrDefault(
                    r => string.Equals(r.EntityLogicalName, group.Key, StringComparison.OrdinalIgnoreCase));

                var affected = FailedRecordCount.Of(group);
                var topErrors = group
                    .Select(e => e.Message)
                    .Where(m => !string.IsNullOrEmpty(m))
                    .GroupBy(m => m)
                    .OrderByDescending(g => g.Count())
                    .Take(3)
                    .Select(g => g.Key)
                    .ToList();

                report.EntitiesSummary.Add(new EntityErrorSummary
                {
                    EntityLogicalName = group.Key,
                    TotalRecords = entityResult?.RecordCount ?? group.Count(),
                    FailureCount = affected.Failed + affected.Incomplete,
                    TopErrors = topErrors
                });
            }

            // Build detailed error list
            foreach (var error in errors)
            {
                var pattern = ClassifyError(error);
                report.Errors.Add(new DetailedError
                {
                    Phase = error.Phase.ToString(),
                    EntityLogicalName = error.EntityLogicalName ?? string.Empty,
                    RecordId = error.RecordId,
                    RecordIndex = error.RecordIndex,
                    ErrorCode = error.ErrorCode,
                    Operation = error.Operation,
                    IsUnconfirmed = error.IsUnconfirmed,
                    Message = error.Message,
                    RefusedBatch = error.RefusedBatch,
                    Pattern = !string.IsNullOrEmpty(pattern) ? pattern : null,
                    Timestamp = error.Timestamp,
                    Diagnostics = ImportErrorClassifier.ReferenceEvidence(error.Diagnostics)
                });
            }

            // The manifest retries by table and ID, not by input position. An uncertain write
            // vetoes a retry for that key even if another row for it failed definitively.
            var failedByEntity = errors
                .Where(e => (e.IsRecordFailure || e.IsUnconfirmed) && e.RecordId.HasValue && !string.IsNullOrEmpty(e.EntityLogicalName))
                .GroupBy(e => (Table: e.EntityLogicalName!.ToUpperInvariant(), Id: e.RecordId!.Value))
                .Where(group => !group.Any(error => error.IsUnconfirmed))
                .Select(group => group.First())
                .GroupBy(e => e.EntityLogicalName!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(e => e.RecordId!.Value).Distinct().ToList());

            if (failedByEntity.Count > 0)
            {
                report.RetryManifest = new RetryManifest
                {
                    GeneratedAt = DateTime.UtcNow,
                    SourceFile = sourceFile,
                    FailedRecordsByEntity = failedByEntity
                };
            }

            return report;
        }

        /// <summary>
        /// Detects common error patterns in the error list.
        /// </summary>
        private static Dictionary<string, int> DetectErrorPatterns(IReadOnlyList<MigrationError> errors)
        {
            var patterns = new Dictionary<string, int>();

            foreach (var error in errors)
            {
                var patternKey = ClassifyError(error);
                if (!string.IsNullOrEmpty(patternKey))
                {
                    patterns.TryGetValue(patternKey, out var count);
                    patterns[patternKey] = count + 1;
                }
            }

            return patterns
                .OrderByDescending(p => p.Value)
                .ToDictionary(p => p.Key, p => p.Value);
        }

        /// <summary>
        /// The error's pattern, from the classifier shared with the console and the errors file.
        /// </summary>
        internal static string ClassifyError(MigrationError error) => ImportErrorClassifier.Classify(error);

        /// <summary>
        /// Custom TimeSpan converter for JSON serialization.
        /// Serializes as ISO 8601 duration string.
        /// </summary>
        private class TimeSpanConverter : JsonConverter<TimeSpan>
        {
            public override TimeSpan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                var value = reader.GetString();
                return value != null ? TimeSpan.Parse(value) : TimeSpan.Zero;
            }

            public override void Write(Utf8JsonWriter writer, TimeSpan value, JsonSerializerOptions options)
            {
                writer.WriteStringValue(value.ToString(@"hh\:mm\:ss\.fff"));
            }
        }
    }
}
