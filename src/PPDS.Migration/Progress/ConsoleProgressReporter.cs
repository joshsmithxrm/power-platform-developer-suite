using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Progress reporter that writes human-readable output to stderr.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This class is not thread-safe. It is designed for single-threaded CLI usage
    /// where progress events are reported sequentially.
    /// </para>
    /// <para>
    /// Progress is written to stderr to keep stdout clean for command results,
    /// enabling piping (e.g., <c>ppds data export | jq</c>) without interference.
    /// </para>
    /// <para>
    /// Uses <see cref="OperationClock"/> for elapsed time to stay synchronized with
    /// MEL log formatters.
    /// </para>
    /// </remarks>
    internal class ConsoleProgressReporter : IProgressReporter
    {
        private const int MaxErrorsToDisplay = 10;
        private const int MaxSuggestionsToDisplay = 3;
        private const int OverallProgressIntervalSeconds = 10;

        private static readonly Regex FullId = new(
            @"(?<![0-9a-fA-F])([0-9a-fA-F]{8})(?:(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|[0-9a-fA-F]{24})(?![0-9a-fA-F])",
            RegexOptions.CultureInvariant);

        // Console output is copied into tickets. The error report keeps the full ids.
        private static string ShortenIds(string message) => FullId.Replace(message, "$1...");

        private string? _lastEntity;
        private int _lastProgress;
        private DateTime _lastOverallProgressTime = DateTime.MinValue;

        /// <inheritdoc />
        public string OperationName { get; set; } = "Operation";

        /// <inheritdoc />
        public void Report(ProgressEventArgs args)
        {
            var elapsed = OperationClock.Elapsed;
            var totalHours = (int)elapsed.TotalHours;
            var prefix = $"[+{totalHours:D2}:{elapsed.Minutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds:000}]";

            switch (args.Phase)
            {
                case MigrationPhase.Analyzing:
                    Console.Error.WriteLine($"{prefix} {args.Message}");
                    break;

                case MigrationPhase.Exporting:
                case MigrationPhase.Importing:
                    // Handle message-only events (e.g., "Writing output file...")
                    if (!string.IsNullOrEmpty(args.Message) && string.IsNullOrEmpty(args.Entity))
                    {
                        Console.Error.WriteLine($"{prefix} {args.Message}");
                        break;
                    }

                    // Handle entity progress events - skip if no entity specified
                    if (string.IsNullOrEmpty(args.Entity))
                    {
                        break;
                    }

                    // Use unique key for M2M relationships to track progress separately
                    var progressKey = string.IsNullOrEmpty(args.Relationship)
                        ? args.Entity
                        : $"{args.Entity}:{args.Relationship}";

                    // Track if this is a new entity (for overall progress display)
                    var isNewEntity = progressKey != _lastEntity;

                    if (isNewEntity || args.Current == args.Total || ShouldUpdate(args.Current))
                    {
                        var phase = args.Phase == MigrationPhase.Exporting ? "Export" : "Import";
                        var tierInfo = args.TierNumber.HasValue ? $" (Tier {args.TierNumber})" : "";
                        var relInfo = !string.IsNullOrEmpty(args.Relationship) ? $" M2M {args.Relationship}" : "";
                        var rps = args.RecordsPerSecond.HasValue ? $" @ {args.RecordsPerSecond:F1} rec/s" : "";
                        var pct = args.Total > 0 ? $" ({args.PercentComplete:F0}%)" : "";
                        var eta = args.EstimatedRemaining.HasValue ? $" | ETA: {FormatEta(args.EstimatedRemaining.Value)}" : "";
                        var filterInfo = args.FilterApplied ? " (filtered)" : "";

                        // The bulk progress count includes writes without a confirmed response.
                        var failureLabel = args.Phase == MigrationPhase.Importing ? "need review" : "failed";
                        var failureInfo = args.FailureCount > 0
                            ? $" [{args.SuccessCount} ok, {args.FailureCount} {failureLabel}]"
                            : "";

                        Console.Error.WriteLine($"{prefix} [{phase}] {args.Entity}{relInfo}{tierInfo}{filterInfo}: {args.Current:N0}/{args.Total:N0}{pct}{rps}{eta}{failureInfo}");

                        // Show filter description on first progress report for this entity
                        if (isNewEntity && args.FilterApplied && !string.IsNullOrEmpty(args.FilterDescription))
                        {
                            Console.ForegroundColor = ConsoleColor.DarkGray;
                            Console.Error.WriteLine($"        filter: {args.FilterDescription}");
                            Console.ResetColor();
                        }

                        // Show sample errors for real-time visibility
                        if (args.FailureCount > 0 && args.ErrorSamples?.Count > 0)
                        {
                            Console.ForegroundColor = ConsoleColor.Yellow;
                            foreach (var error in args.ErrorSamples.Take(2))
                            {
                                var idPrefix = error.RecordId.HasValue
                                    ? $"[{error.RecordId.Value.ToString("D")[..8]}...] "
                                    : "";
                                var message = ShortenIds(error.Message);
                                var shortMessage = message.Length > 80 ? message[..77] + "..." : message;
                                Console.Error.WriteLine($"        {idPrefix}{shortMessage}");
                            }
                            Console.ResetColor();
                        }

                        _lastEntity = progressKey;
                        _lastProgress = args.Current;
                    }

                    // Show overall progress: on entity change or periodic interval
                    if (args.OverallTotal.HasValue && args.OverallProcessed.HasValue &&
                        (isNewEntity || ShouldShowOverallProgress()))
                    {
                        var overallPct = args.OverallPercentComplete;
                        var tierInfo = args.TierNumber.HasValue && args.TotalTiers.HasValue
                            ? $" | Tier {args.TierNumber}/{args.TotalTiers}"
                            : "";

                        // Estimate overall ETA based on current rate
                        var overallEta = "";
                        if (args.RecordsPerSecond.HasValue && args.RecordsPerSecond > 0)
                        {
                            var remainingRecords = args.OverallTotal.Value - args.OverallProcessed.Value;
                            var etaSeconds = remainingRecords / args.RecordsPerSecond.Value;
                            if (etaSeconds > 0 && etaSeconds < 86400) // Cap at 24 hours
                            {
                                overallEta = $" | ETA: {FormatEta(TimeSpan.FromSeconds(etaSeconds))}";
                            }
                        }

                        Console.ForegroundColor = ConsoleColor.Cyan;
                        Console.Error.WriteLine($"{prefix} Overall: {args.OverallProcessed:N0}/{args.OverallTotal:N0} ({overallPct:F0}%){tierInfo}{overallEta}");
                        Console.ResetColor();

                        _lastOverallProgressTime = DateTime.UtcNow;
                    }
                    break;

                case MigrationPhase.ProcessingDeferredFields:
                    // Handle cases where Field might be null or empty
                    if (!string.IsNullOrEmpty(args.Field) && args.Total > 0)
                    {
                        var successInfo = args.SuccessCount > 0 ? $" ({args.SuccessCount} updated)" : "";
                        Console.Error.WriteLine($"{prefix} [Deferred] {args.Entity}.{args.Field}: {args.Current:N0}/{args.Total:N0}{successInfo}");
                    }
                    else if (!string.IsNullOrEmpty(args.Message))
                    {
                        Console.Error.WriteLine($"{prefix} [Deferred] {args.Entity}: {args.Message}");
                    }
                    break;

                case MigrationPhase.ProcessingRelationships:
                    Console.Error.WriteLine($"{prefix} [M2M] {args.Relationship}: {args.Current:N0}/{args.Total:N0}");
                    break;

                default:
                    if (!string.IsNullOrEmpty(args.Message))
                    {
                        Console.Error.WriteLine($"{prefix} {args.Message}");
                    }
                    break;
            }
        }

        /// <inheritdoc />
        public void Complete(MigrationResult result)
        {
            Console.Error.WriteLine();

            // Header line: "Export succeeded." or "Export completed with errors."
            if (result.Success)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.Error.WriteLine($"{OperationName} succeeded.");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.Error.WriteLine($"{OperationName} completed with errors.");
            }
            Console.ResetColor();

            // Summary line: "    42,366 record(s) in 00:00:08 (4,774.5 rec/s)"
            // Include M2M breakdown if present: "... [42,000 entities + 366 M2M]"
            var m2mBreakdown = !result.EntityFailureCount.HasValue && result.M2MCount.HasValue && result.M2MCount.Value > 0
                ? $" [{result.SuccessCount - result.M2MCount.Value:N0} entities + {result.M2MCount.Value:N0} M2M]"
                : "";
            Console.Error.WriteLine($"    {result.SuccessCount:N0} record(s) in {result.Duration:hh\\:mm\\:ss} ({result.RecordsPerSecond:F1} rec/s){m2mBreakdown}");

            // Source vs imported comparison when there are failures
            // Only show when failures exist to avoid confusion from deferred field/M2M counts inflating SuccessCount
            // Also shown when tables marked skip had records, so those are not read as imported.
            if (result.EntityFailureCount.HasValue &&
                (result.M2MCount.HasValue || result.RelationshipsFailed.HasValue || result.RelationshipsSkipped.HasValue))
                Console.Error.WriteLine($"    Links: {result.M2MCount ?? 0:N0} confirmed, {result.RelationshipsFailed ?? 0:N0} failed, {result.RelationshipsSkipped ?? 0:N0} skipped");
            var filtered = result.FilteredRecordCount.GetValueOrDefault();
            if (filtered > 0) Console.Error.WriteLine($"    Filtered rows: {filtered:N0}");
            if (result.EmptyTables.Count > 0)
                Console.Error.WriteLine($"    Tables with no records: {string.Join(", ", result.EmptyTables)}");
            if (result.SkippedTables.Count > 0)
                Console.Error.WriteLine($"    Tables marked skip: {string.Join(", ", result.SkippedTables)}");
            var skippedCount = result.SkippedRecordCount.GetValueOrDefault();
            var notAttempted = result.NotAttemptedCount.GetValueOrDefault();
            var unconfirmed = result.UnconfirmedCount;
            var unconfirmedRecords = result.RecordsUnconfirmed ??
                result.Errors.Count(e => e.IsUnconfirmed && e.Phase != MigrationPhase.ProcessingDeferredFields);
            if (result.SourceRecordCount.HasValue && (result.FailureCount > 0 || skippedCount > 0 || unconfirmed > 0 || notAttempted > 0))
            {
                // Exclude M2M relationship failures — SourceRecordCount only covers entity records.
                // Exclude unresolved-lookup failures too: those records were written, without their deferred lookups.
                var entityFailureCount = result.EntityFailureCount ?? result.FailureCount
                    - result.RelationshipsFailed.GetValueOrDefault()
                    - result.UnresolvedLookupFailures.GetValueOrDefault();
                var importedCount = result.RecordsImported
                    ?? (result.SourceRecordCount.Value - entityFailureCount - skippedCount - unconfirmedRecords - notAttempted);
                var unsentPart = notAttempted > 0 ? $" | Not attempted: {notAttempted:N0}" : "";
                var skippedPart = skippedCount > 0 ? $" | Skipped (table marked skip): {skippedCount:N0}" : "";
                Console.Error.WriteLine($"        Source: {result.SourceRecordCount.Value:N0} | Imported: {importedCount:N0}{skippedPart} | Failed: {entityFailureCount:N0}{unsentPart}");
            }

            if (result.DeferredUpdatesNotAttempted.GetValueOrDefault() > 0)
            {
                Console.Error.WriteLine($"    {result.DeferredUpdatesNotAttempted:N0} deferred lookup update(s) not attempted.");
            }

            if (unconfirmed > 0)
            {
                Console.Error.WriteLine($"    {unconfirmed:N0} write(s) unconfirmed. Verify the target before retrying.");
            }

            if (result.RecordsIncomplete.GetValueOrDefault() > 0)
            {
                Console.Error.WriteLine($"    {result.RecordsIncomplete:N0} imported record(s) incomplete: a deferred lookup, file upload, state change or duplicate rule publication failed");
            }

            if (result.UnresolvedLookupFailures.GetValueOrDefault() > 0)
            {
                Console.Error.WriteLine($"    {result.UnresolvedLookupFailures:N0} record(s) failed on an unresolved lookup: none of their deferred lookups was set");
            }

            if (result.UnresolvedLookupsSkipped.GetValueOrDefault() > 0)
            {
                Console.Error.WriteLine($"    {result.UnresolvedLookupsSkipped:N0} unresolved lookup(s) left unset");
            }

            // Show created/updated breakdown for upsert operations
            if (result.CreatedCount.HasValue && result.UpdatedCount.HasValue)
            {
                Console.Error.WriteLine($"        Created: {result.CreatedCount:N0} | Updated: {result.UpdatedCount:N0}");
            }

            // Error count if any
            // With an entity failure count, failed links are not part of FailureCount.
            var errorCount = result.FailureCount +
                (result.EntityFailureCount.HasValue ? result.RelationshipsFailed.GetValueOrDefault() : 0);
            if (errorCount > 0)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.Error.WriteLine($"    {errorCount:N0} Error(s)");
                Console.ResetColor();

                // Show per-entity breakdown
                var byEntity = result.Errors
                    .Where(e => e.IsRecordFailure && !string.IsNullOrEmpty(e.EntityLogicalName))
                    .GroupBy(e => e.EntityLogicalName!, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .Take(5)
                    .ToList();

                if (byEntity.Count > 0)
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("Failures by entity:");
                    foreach (var group in byEntity)
                    {
                        var records = FailedRecordCount.Of(group);
                        var parts = new List<string>();
                        if (records.Failed > 0) parts.Add($"{records.Failed:N0} failed");
                        if (records.Incomplete > 0) parts.Add($"{records.Incomplete:N0} incomplete");
                        if (parts.Count == 0) parts.Add($"{group.Count():N0} error(s) for the whole table");
                        Console.Error.WriteLine($"  {group.Key}: {string.Join(", ", parts)}");
                        // Show sample RecordIds if available
                        var sampleIds = group
                            .Where(e => e.RecordId.HasValue)
                            .Select(e => e.RecordId!.Value)
                            .Distinct()
                            .Take(3)
                            .Select(id => id.ToString("D")[..8] + "...");
                        if (sampleIds.Any())
                        {
                            Console.ForegroundColor = ConsoleColor.DarkGray;
                            Console.Error.WriteLine($"    Sample IDs: {string.Join(", ", sampleIds)}");
                            Console.ResetColor();
                        }
                    }
                }
            }
            else
            {
                Console.Error.WriteLine($"    0 Error(s)");
            }

            // Display error details if available
            if (result.Errors?.Count > 0)
            {
                // Detect patterns in errors for actionable suggestions
                var patterns = DetectErrorPatterns(result.Errors);

                Console.Error.WriteLine();
                Console.ForegroundColor = ConsoleColor.Red;

                // Show pattern summary if most errors share the same cause
                if (patterns.Count > 0)
                {
                    var topPattern = patterns.First();
                    if (topPattern.Value >= result.Errors.Count * 0.8) // 80%+ same error
                    {
                        Console.Error.WriteLine($"Error Pattern: {topPattern.Value:N0} of {result.Errors.Count:N0} errors share the same cause:");
                        Console.Error.WriteLine($"  {GetPatternDescription(topPattern.Key)}");

                        // Keep available field diagnostics without guessing the relationship type.
                        if (topPattern.Key is "MISSING_PARENT" or "MISSING_REFERENCE")
                        {
                            var fieldNames = ExtractDiagnosticFieldNames(result.Errors, topPattern.Key);
                            if (fieldNames.Count > 0)
                            {
                                Console.Error.WriteLine($"  Candidate lookup fields: {string.Join(", ", fieldNames)}");
                            }
                        }
                    }
                    else
                    {
                        Console.Error.WriteLine($"Errors ({result.Errors.Count:N0}):");
                        foreach (var error in result.Errors.Take(MaxErrorsToDisplay))
                        {
                            var entity = !string.IsNullOrEmpty(error.EntityLogicalName) ? $"{error.EntityLogicalName}: " : "";
                            var index = error.RecordIndex.HasValue ? $"[{error.RecordIndex}] " : "";
                            Console.Error.WriteLine($"  - {entity}{index}{ShortenIds(error.Message)}");
                        }

                        if (result.Errors.Count > MaxErrorsToDisplay)
                        {
                            Console.Error.WriteLine($"  ... and {result.Errors.Count - MaxErrorsToDisplay} more errors");
                        }
                    }
                }
                else
                {
                    Console.Error.WriteLine($"Errors ({result.Errors.Count:N0}):");
                    foreach (var error in result.Errors.Take(MaxErrorsToDisplay))
                    {
                        var entity = !string.IsNullOrEmpty(error.EntityLogicalName) ? $"{error.EntityLogicalName}: " : "";
                        var index = error.RecordIndex.HasValue ? $"[{error.RecordIndex}] " : "";
                        Console.Error.WriteLine($"  - {entity}{index}{ShortenIds(error.Message)}");
                    }

                    if (result.Errors.Count > MaxErrorsToDisplay)
                    {
                        Console.Error.WriteLine($"  ... and {result.Errors.Count - MaxErrorsToDisplay} more errors");
                    }
                }
                Console.ResetColor();

                WriteSuggestions(patterns.Keys, result.Errors);
            }

            // Show API call statistics if available
            if (result.PoolStatistics != null && result.PoolStatistics.RequestsServed > 0)
            {
                Console.Error.WriteLine();
                Console.ForegroundColor = ConsoleColor.DarkGray;
                var apiLine = $"    API calls: {result.PoolStatistics.RequestsServed:N0}";
                if (result.PoolStatistics.ThrottleEvents > 0)
                {
                    apiLine += $" ({result.PoolStatistics.ThrottleEvents:N0} throttled, {result.PoolStatistics.TotalBackoffTime.TotalSeconds:F1}s backoff)";
                }
                Console.Error.WriteLine(apiLine);
                Console.ResetColor();
            }

            Console.Error.WriteLine();
        }

        /// <summary>
        /// Detects common error patterns in the error list.
        /// </summary>
        private static Dictionary<string, int> DetectErrorPatterns(IReadOnlyList<MigrationError> errors)
        {
            var patterns = new Dictionary<string, int>();

            foreach (var error in errors)
            {
                var patternKey = ImportErrorClassifier.Classify(error);
                if (!string.IsNullOrEmpty(patternKey))
                {
                    patterns.TryGetValue(patternKey, out var count);
                    patterns[patternKey] = count + 1;
                }
            }

            // Sort by count descending
            return patterns
                .OrderByDescending(p => p.Value)
                .ToDictionary(p => p.Key, p => p.Value);
        }

        /// <summary>
        /// Gets a human-readable description for an error pattern.
        /// </summary>
        private static string GetPatternDescription(string patternKey) => patternKey switch
        {
            ImportErrorClassifier.UnconfirmedWrite => "Write outcome unconfirmed. Verify the target before retrying.",
            "MISSING_USER" => "Referenced systemuser does not exist in target environment",
            "MISSING_TEAM" => "Referenced team does not exist in target environment",
            "MISSING_REFERENCE" => "Referenced record does not exist in target environment",
            "MISSING_PARENT" => "Referenced parent record does not exist in target environment",
            "MISSING_RECORD" => "Record to update does not exist in target environment",
            ImportErrorClassifier.UnattributedBatchFault => "The update batch failed. The fault does not identify a cause for this row",
            "MISSING_RECORD_IN_BATCH" => "The update error names another input record. Verify each outcome separately",
            "DUPLICATE_RECORD" => "Record already exists (duplicate detected)",
            "PERMISSION_DENIED" => "Insufficient permissions for the reported operation",
            "REQUIRED_FIELD" => "Required field is missing or null",
            "POOL_EXHAUSTION" => "No connection was available from the connection pool",
            "BULK_NOT_SUPPORTED" => "The table does not support bulk operations",
            "UNRESOLVED_LOOKUP" => "Deferred lookups could not be resolved; the import stopped after the entity phase",
            _ => "Unknown error pattern"
        };

        private static void WriteSuggestions(IEnumerable<string> patterns, IReadOnlyList<MigrationError> errors)
        {
            var suggestions = GetActionableSuggestions(patterns, errors);
            if (suggestions.Count == 0)
                return;

            Console.Error.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.Error.WriteLine("Suggested fixes:");
            foreach (var suggestion in suggestions.Take(MaxSuggestionsToDisplay))
            {
                Console.Error.WriteLine($"  -> {suggestion}");
            }
            Console.ResetColor();
        }

        /// <summary>
        /// Gets actionable suggestions based on detected error patterns.
        /// </summary>
        private static List<string> GetActionableSuggestions(
            IEnumerable<string> patterns, IReadOnlyList<MigrationError> errors)
        {
            var suggestions = new List<string>();

            foreach (var pattern in patterns)
            {
                switch (pattern)
                {
                    case "MISSING_USER":
                        suggestions.Add("Check the referenced user ID and confirm that the user exists in the target");
                        suggestions.Add("Review --user-mapping for user references before importing");
                        break;

                    case "MISSING_TEAM":
                        suggestions.Add("Check the referenced team ID and confirm that the team exists in the target");
                        break;

                    case "MISSING_RECORD":
                        suggestions.Add("Verify the target ID and the selected Update mode before changing any data");
                        break;

                    case "MISSING_RECORD_IN_BATCH":
                        suggestions.Add("Compare the reported ID with the submitted records and verify their state before retrying");
                        break;

                    case "MISSING_REFERENCE":
                        suggestions.Add("Check the referenced ID and table in the target environment");
                        break;

                    case "MISSING_PARENT":
                        suggestions.Add("Parent records must exist before child records can reference them");
                        suggestions.Add("Check self-referential lookups (e.g., parentaccountid) — the referenced record may not have been imported yet");
                        break;

                    case "DUPLICATE_RECORD":
                        suggestions.Add("Check record IDs, alternate key values and duplicate detection rules in the target");
                        break;

                    case "PERMISSION_DENIED":
                        var privileges = errors
                            .Where(e => ImportErrorClassifier.Classify(e) == ImportErrorClassifier.PermissionDenied)
                            .Select(e => ImportErrorClassifier.NamedPrivilege(e.Message))
                            .Where(name => !string.IsNullOrEmpty(name))
                            .Distinct(StringComparer.OrdinalIgnoreCase);
                        var named = string.Join(", ", privileges);
                        suggestions.Add(named.Length == 0
                            ? "Check the effective caller's access for the reported operation in the target environment"
                            : $"Check the effective caller's privileges in the target environment ({named})");
                        break;

                    case "REQUIRED_FIELD":
                        suggestions.Add("Ensure required fields are populated in the source data");
                        suggestions.Add("Check entity metadata for required field definitions");
                        break;
                }
            }

            // Deduplicate suggestions
            return suggestions.Distinct().ToList();
        }

        /// <summary>
        /// Extracts unique field names from error diagnostics.
        /// </summary>
        private static List<string> ExtractDiagnosticFieldNames(IReadOnlyList<MigrationError> errors, string pattern)
        {
            return errors
                .Where(e => e.Diagnostics != null && ImportErrorClassifier.Classify(e) == pattern)
                .SelectMany(e => e.Diagnostics!)
                .Where(d => !string.IsNullOrEmpty(d.FieldName))
                .Select(d => d.FieldName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <inheritdoc />
        public void Error(Exception exception, string? context = null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine();
            // An import error quotes Dataverse. Other errors can hold an id that the reader has to use.
            Console.Error.WriteLine($"ERROR: {(exception is ImportFailureException ? ShortenIds(exception.Message) : exception.Message)}");
            if (!string.IsNullOrEmpty(context))
            {
                Console.Error.WriteLine($"Context: {context}");
            }
            Console.ResetColor();
            if (exception is ImportFailureException failure)
            {
                if (failure.RejectedCount.HasValue)
                    Console.Error.WriteLine($"    Rows: {failure.RejectedCount:N0} rejected, {failure.NotAttemptedCount:N0} not attempted.");
                if (failure.UnconfirmedCount > 0)
                {
                    Console.Error.WriteLine($"    {failure.UnconfirmedCount:N0} write(s) unconfirmed. Verify the target before retrying.");
                }
                var pattern = ImportErrorClassifier.Classify(failure.Error);
                if (pattern.Length > 0)
                {
                    Console.Error.WriteLine($"Error Pattern: {GetPatternDescription(pattern)}");
                    WriteSuggestions(new[] { pattern }, new[] { failure.Error });
                }
            }
        }

        /// <inheritdoc />
        public void Reset()
        {
            OperationClock.Start();
            _lastEntity = null;
            _lastProgress = 0;
        }

        private bool ShouldUpdate(int current)
        {
            // Update every 1000 records or 100 records, whichever comes first
            return current - _lastProgress >= 1000 || current - _lastProgress >= 100;
        }

        private bool ShouldShowOverallProgress()
        {
            // Show overall progress every N seconds
            return (DateTime.UtcNow - _lastOverallProgressTime).TotalSeconds >= OverallProgressIntervalSeconds;
        }

        /// <summary>
        /// Formats a TimeSpan for ETA display, handling hour+ durations correctly.
        /// </summary>
        private static string FormatEta(TimeSpan eta)
        {
            if (eta.TotalHours >= 1)
            {
                return $"{(int)eta.TotalHours}:{eta.Minutes:D2}:{eta.Seconds:D2}";
            }
            return $"{eta.Minutes}:{eta.Seconds:D2}";
        }
    }
}
