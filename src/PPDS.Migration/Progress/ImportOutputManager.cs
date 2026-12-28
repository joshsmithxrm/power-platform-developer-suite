using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PPDS.Migration.Import;

namespace PPDS.Migration.Progress
{
    /// <summary>
    /// Manages streaming output for import operations.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Produces three output files:
    /// <list type="bullet">
    ///   <item><c>{basePath}.errors.jsonl</c> - JSON Lines format, one error per line (streamed immediately)</item>
    ///   <item><c>{basePath}.progress.log</c> - Human-readable progress log (streamed immediately)</item>
    ///   <item><c>{basePath}.summary.json</c> - Final summary report (written on completion)</item>
    /// </list>
    /// </para>
    /// <para>
    /// Thread Safety: All logging methods are thread-safe and can be called concurrently.
    /// Disposal waits for writes inside a stream lock. A pending write may throw
    /// <see cref="ObjectDisposedException"/>. Await summary writing before disposing.
    /// </para>
    /// <para>
    /// Errors and progress are flushed after each entry. After a stream write fails,
    /// further writes to that stream and summary creation are refused. Use one manager
    /// per import. Finish logging before writing the summary. Once the summary opens,
    /// public log writes are refused even if the summary later fails.
    /// </para>
    /// </remarks>
    public sealed class ImportOutputManager : IAsyncDisposable, IDisposable
    {
        private readonly string _basePath;
        private string ErrorFile { get; }
        private string ProgressFile { get; }
        private string SummaryFile { get; }
        private readonly Lazy<(StreamWriter Errors, StreamWriter Progress)> _streams;
        private readonly object _errorLock = new();
        private readonly object _progressLock = new();
        private readonly DateTime _startTime;
        private readonly Action<StreamWriter, string> _writeLine = static (writer, line) => writer.WriteLine(line);
        private readonly object _writerIdentity = new();
        private volatile bool _errorWriteFailed;
        private volatile bool _progressWriteFailed;
        private bool _importClaimed;
        private bool _summaryOpened;
        private int _errorCount;
        // Each successfully written line belongs to at most one outcome bucket.
        private readonly FailedRecordCount _failedRecords = new();
        private int _recordsUnconfirmed;
        private int _deferredUpdatesUnconfirmed;
        private int _disposed;

        private static readonly JsonSerializerOptions JsonLineOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };

        private static readonly JsonSerializerOptions SummaryJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            Converters = { new TimeSpanConverter() }
        };

        /// <summary>
        /// Creates a new output manager for the specified base path.
        /// </summary>
        /// <param name="basePath">
        /// Base path for output files. Files will be created as:
        /// {basePath}.errors.jsonl, {basePath}.progress.log, {basePath}.summary.json
        /// </param>
        /// <remarks>Use a fresh base path per import. Files are created on first use, never overwritten.</remarks>
        /// <exception cref="IOException">An alternate data stream was requested.</exception>
        /// <exception cref="ArgumentNullException">Thrown when basePath is null.</exception>
        public ImportOutputManager(string basePath)
        {
            ArgumentNullException.ThrowIfNull(basePath);
            // Keep the public spelling, but resolve the destination before deferred creation.
            _basePath = basePath;
            var directory = Environment.CurrentDirectory;
            ErrorFile = Resolve(ErrorsPath);
            ProgressFile = Resolve(ProgressPath);
            SummaryFile = Resolve(SummaryPath);

            string Resolve(string path)
            {
                var full = Path.GetFullPath(path, directory);
                if (OperatingSystem.IsWindows() && full[Path.GetPathRoot(full)!.Length..].Contains(':'))
                {
                    throw new IOException("Choose a report base path without an alternate data stream.");
                }
                return full;
            }

            _startTime = DateTime.UtcNow;
            // The importer validates the source before its first report call. Disposal must also
            // be a no-op if a duplicate, schema mismatch or other refusal prevented that call.
            _streams = new Lazy<(StreamWriter, StreamWriter)>(OpenStreams);
        }

        internal ImportOutputManager(string basePath, Action<StreamWriter, string> writeLine) : this(basePath)
        {
            _writeLine = writeLine;
        }

        // Checking the set first avoids partial output in the ordinary occupied-path case.
        // Exclusive creation protects each actual destination, including aliases and late arrivals.
        private static StreamWriter CreateOutput(string path) =>
            new(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read });

        private static IOException OccupiedDestination() =>
            new("Import output already exists. Choose an unused base path for " +
                ".errors.jsonl, .progress.log and .summary.json.");

        private (StreamWriter Errors, StreamWriter Progress) OpenStreams()
        {
            if (Path.Exists(ErrorFile) || Path.Exists(ProgressFile) || Path.Exists(SummaryFile))
                throw OccupiedDestination();

            return CreateStreams();
        }

        // A competing file can appear after the preflight. Transfer ownership to
        // the caller only when both writers are ready.
        internal (StreamWriter Errors, StreamWriter Progress) CreateStreams()
        {
            StreamWriter? errors = null;
            StreamWriter? progress = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ErrorFile)!);
                errors = CreateOutput(ErrorFile);
                progress = CreateOutput(ProgressFile);
                errors.AutoFlush = true;
                progress.AutoFlush = true;
                progress.WriteLine($"[{DateTime.Now:HH:mm:ss}] Import started");
                return (errors, progress);
            }
            catch (Exception ex)
            {
                using (errors)
                using (progress)
                {
                    if (ex is IOException or UnauthorizedAccessException)
                        throw new IOException("Could not create import reports. Choose a writable, unused base path.", ex);
                    throw;
                }
            }
        }

        /// <summary>
        /// Gets the path to the errors file (.errors.jsonl).
        /// </summary>
        public string ErrorsPath => $"{_basePath}.errors.jsonl";

        /// <summary>
        /// Gets the path to the progress log file (.progress.log).
        /// </summary>
        public string ProgressPath => $"{_basePath}.progress.log";

        /// <summary>
        /// Gets the path to the summary file (.summary.json).
        /// </summary>
        public string SummaryPath => $"{_basePath}.summary.json";

        /// <summary>
        /// Gets the number of errors logged so far.
        /// </summary>
        public int ErrorCount => _errorCount;

        internal const string IncompleteMessage =
            "Report output is incomplete. Check the target before retrying with a fresh report name.";

        internal bool HasStreamFailure => _errorWriteFailed || _progressWriteFailed;

        internal void BeginImport()
        {
            lock (_progressLock)
            {
                ThrowIfDisposed();
                if (_importClaimed || _summaryOpened || HasStreamFailure)
                    throw new IOException("Use a new report manager and a fresh base path for each import.");
                // SDK callers can log setup before import, opening both streams.
                // The summary destination must still be free when the import starts.
                if (Path.Exists(SummaryFile))
                    throw OccupiedDestination();
                _importClaimed = true;
            }
            LogProgress("Import preflight complete");
        }

        // A parallel task can throw an unrelated IOException after a stream has failed.
        // Identify only this manager's writes without retaining the manager or its paths.
        internal sealed class WriteFailure : IOException
        {
            internal object Identity { get; }
            internal bool ErrorStream { get; }

            internal WriteFailure(object identity, bool errorStream, int? code = null)
                : base(errorStream ? "Could not write the import error report." : "Could not write the import progress log.")
            {
                Identity = identity;
                ErrorStream = errorStream;
                if (code.HasValue) HResult = code.Value;
            }
        }

        internal WriteFailure? IdentifyWriteFailure(Exception ex) =>
            ex is WriteFailure failure && failure.Identity == _writerIdentity ? failure : null;

        // Keep the other stream available for completed entities still reporting their errors.
        // A later successful write cannot repair a missing or partially written line.
        private void WriteLine(StreamWriter writer, string line, bool errorStream)
        {
            if (errorStream ? _errorWriteFailed : _progressWriteFailed)
                throw new WriteFailure(_writerIdentity, errorStream);

            try
            {
                // A malformed surrogate left in the writer can throw again on disposal.
                // JSON lines have already been encoded safely by the serializer.
                if (!errorStream)
                    _ = writer.Encoding.GetByteCount(line);
                _writeLine(writer, line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EncoderFallbackException)
            {
                if (errorStream) _errorWriteFailed = true;
                else _progressWriteFailed = true;
                // File exceptions can include local paths, including in inner exceptions.
                throw new WriteFailure(_writerIdentity, errorStream, ex.HResult);
            }
        }

        /// <summary>
        /// Logs an error immediately to the errors file.
        /// Thread-safe.
        /// </summary>
        /// <param name="error">The error to log.</param>
        public void LogError(MigrationError error)
        {
            if (error == null) return;
            ThrowIfDisposed();

            var line = new ErrorLine
            {
                Phase = error.Phase.ToString(),
                Entity = error.EntityLogicalName,
                RecordId = error.RecordId,
                RecordIndex = error.RecordIndex,
                Operation = error.Operation,
                IsUnconfirmed = error.IsUnconfirmed,
                ErrorCode = error.ErrorCode,
                Message = error.Message,
                RefusedBatch = error.RefusedBatch,
                Pattern = ErrorReportWriter.ClassifyError(error),
                Timestamp = error.Timestamp
            };

            // Remove empty pattern
            if (string.IsNullOrEmpty(line.Pattern))
            {
                line.Pattern = null;
            }

            string json;
            try
            {
                line.Diagnostics = ImportErrorClassifier.ReferenceEvidence(error.Diagnostics);
                json = JsonSerializer.Serialize(line, JsonLineOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Enumerating caller-provided diagnostics can itself perform I/O.
                lock (_errorLock)
                {
                    ThrowIfSummaryOpened();
                    _errorWriteFailed = true;
                }
                throw new WriteFailure(_writerIdentity, errorStream: true, ex.HResult);
            }

            lock (_errorLock)
            {
                ThrowIfDisposed();
                ThrowIfSummaryOpened();
                WriteLine(_streams.Value.Errors, json, errorStream: true);
                Interlocked.Increment(ref _errorCount);
                _failedRecords.Add(error);
                if (error.IsUnconfirmed)
                {
                    if (error.Phase == MigrationPhase.ProcessingDeferredFields)
                        _deferredUpdatesUnconfirmed++;
                    else
                        _recordsUnconfirmed++;
                }
            }
        }

        /// <summary>
        /// Logs a progress message immediately to the progress log.
        /// Thread-safe.
        /// </summary>
        /// <param name="message">The progress message.</param>
        public void LogProgress(string message) => WriteProgress(message, completion: false);

        private void WriteProgress(string message, bool completion)
        {
            if (string.IsNullOrEmpty(message)) return;
            lock (_progressLock)
            {
                ThrowIfDisposed();
                if (!completion) ThrowIfSummaryOpened();
                WriteLine(_streams.Value.Progress, $"[{DateTime.Now:HH:mm:ss}] {message}", errorStream: false);
            }
        }

        /// <summary>
        /// Logs entity progress with rate information.
        /// Thread-safe.
        /// </summary>
        /// <param name="entityLogicalName">Entity logical name.</param>
        /// <param name="processed">Records processed.</param>
        /// <param name="total">Total records.</param>
        /// <param name="recordsPerSecond">Current throughput.</param>
        public void LogEntityProgress(string entityLogicalName, int processed, int total, double recordsPerSecond)
        {
            ThrowIfDisposed();

            var percent = total > 0 ? (processed * 100 / total) : 0;
            var message = $"[{entityLogicalName}] {processed:N0}/{total:N0} ({percent}%) @ {recordsPerSecond:F0} rec/s";

            LogProgress(message);
        }

        /// <summary>
        /// Logs how many records of an entity failed, with the text of one error as an example, and names the errors
        /// file for the others: the records can have failed for different reasons.
        /// Thread-safe.
        /// </summary>
        /// <param name="entityLogicalName">Entity logical name.</param>
        /// <param name="failedRecords">Number of failed records.</param>
        /// <param name="errorSummary">The text of the first error.</param>
        public void LogEntityError(string entityLogicalName, int failedRecords, string errorSummary)
        {
            ThrowIfDisposed();

            var message = failedRecords == 1
                ? $"[{entityLogicalName}] ERROR: 1 record failed: {errorSummary}"
                : $"[{entityLogicalName}] ERROR: {failedRecords:N0} records failed. {Path.GetFileName(ErrorsPath)} has the error of each one. The first error: {errorSummary}";

            LogProgress(message);
        }

        /// <summary>
        /// Logs the start of a tier.
        /// Thread-safe.
        /// </summary>
        /// <param name="tierNumber">Tier number.</param>
        /// <param name="entityNames">Entities in this tier.</param>
        public void LogTierStart(int tierNumber, string[] entityNames)
        {
            ThrowIfDisposed();

            var entities = string.Join(", ", entityNames);
            var message = $"Processing tier {tierNumber}: {entities}";

            LogProgress(message);
        }

        /// <summary>
        /// Writes the final summary to the summary file.
        /// Should be called on import completion (success, failure, or cancellation).
        /// </summary>
        /// <param name="result">The import result.</param>
        /// <param name="sourceFile">Source data file path.</param>
        /// <param name="targetEnvironment">Target environment URL.</param>
        /// <param name="executionContext">Optional execution context.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task WriteSummaryAsync(
            ImportResult result,
            string? sourceFile,
            string? targetEnvironment,
            ImportExecutionContext? executionContext = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (HasStreamFailure)
                throw new IOException(IncompleteMessage);

            int loggedLines, failedRecords, recordsUnconfirmed, deferredUpdatesUnconfirmed;
            int recordsIncomplete;
            lock (_errorLock)
            {
                loggedLines = _errorCount;
                failedRecords = result.StoppedWriteFailureCount ?? _failedRecords.Failed;
                recordsIncomplete = Math.Max(result.RecordsIncomplete, _failedRecords.Incomplete);
                recordsUnconfirmed = Math.Max(result.RecordsUnconfirmed, _recordsUnconfirmed);
                deferredUpdatesUnconfirmed = Math.Max(result.DeferredUpdatesUnconfirmed, _deferredUpdatesUnconfirmed);
            }

            var summary = new ImportSummary
            {
                GeneratedAt = DateTime.UtcNow,
                SourceFile = sourceFile,
                TargetEnvironment = targetEnvironment,
                ExecutionContext = executionContext,
                Success = result.Success,
                Duration = result.Duration,
                TiersProcessed = result.TiersProcessed,
                SourceRecordCount = result.SourceRecordCount,
                RecordsImported = result.RecordsImported,
                RecordsUpdated = result.RecordsUpdated,
                RecordsFailed = failedRecords,
                RecordsIncomplete = recordsIncomplete > 0 ? recordsIncomplete : null,
                RecordsUnconfirmed = recordsUnconfirmed,
                DeferredUpdatesUnconfirmed = deferredUpdatesUnconfirmed,
                RecordsNotAttempted = result.RecordsNotAttempted > 0 ? result.RecordsNotAttempted : null,
                DeferredUpdatesNotAttempted = result.DeferredUpdatesNotAttempted > 0 ? result.DeferredUpdatesNotAttempted : null,
                RelationshipsSkipped = result.RelationshipsSkipped > 0 ? result.RelationshipsSkipped : null,
                RelationshipsProcessed = result.RelationshipsProcessed > 0 ? result.RelationshipsProcessed : null,
                RelationshipsFailed = result.RelationshipsFailed > 0 ? result.RelationshipsFailed : null,
                RecordsPerSecond = result.RecordsPerSecond,
                ErrorPatterns = DetectErrorPatterns(result),
                Entities = result.EntityResults.Count > 0
                    ? result.EntityResults.Select(er => new EntitySummary
                    {
                        Entity = er.EntityLogicalName,
                        Tier = er.TierNumber,
                        Skipped = er.TableSkipped ? true : null,
                        RecordCount = er.RecordCount,
                        SuccessCount = er.SuccessCount,
                        FailureCount = er.FailureCount,
                        UnconfirmedCount = er.UnconfirmedCount > 0 ? er.UnconfirmedCount : null,
                        NotAttemptedCount = er.NotAttemptedCount > 0 ? er.NotAttemptedCount : null,
                        CreatedCount = er.CreatedCount,
                        UpdatedCount = er.UpdatedCount,
                        Duration = er.Duration,
                        RecordsPerSecond = er.Duration.TotalSeconds > 0
                            ? er.SuccessCount / er.Duration.TotalSeconds
                            : 0
                    }).ToList()
                    : null,
                PhaseTiming = result.Phase1Duration > TimeSpan.Zero ||
                              result.Phase2Duration > TimeSpan.Zero ||
                              result.Phase3Duration > TimeSpan.Zero
                    ? new PhaseTiming
                    {
                        EntityImport = result.Phase1Duration,
                        DeferredFields = result.Phase2Duration,
                        Relationships = result.Phase3Duration
                    }
                    : null,
                PoolStatistics = result.PoolStatistics != null
                    ? new PoolStatisticsSummary
                    {
                        RequestsServed = result.PoolStatistics.RequestsServed,
                        ThrottleEvents = result.PoolStatistics.ThrottleEvents,
                        TotalBackoffTime = result.PoolStatistics.TotalBackoffTime,
                        RetriesAttempted = result.PoolStatistics.RetriesAttempted,
                        RetriesSucceeded = result.PoolStatistics.RetriesSucceeded
                    }
                    : null,
                Warnings = result.Warnings.Count > 0
                    ? result.Warnings.Select(w => new WarningSummary
                    {
                        Code = w.Code,
                        Entity = w.Entity,
                        Message = w.Message,
                        Impact = w.Impact
                    }).ToList()
                    : null
            };

            var json = JsonSerializer.Serialize(summary, SummaryJsonOptions);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                StreamWriter summaryWriter;
                // Freeze both streams in disposal order after all caller-owned enumeration.
                // A successful error write during preparation also invalidates this snapshot.
                lock (_errorLock)
                lock (_progressLock)
                {
                    ThrowIfDisposed();
                    ThrowIfSummaryOpened();
                    if (HasStreamFailure || _errorCount != loggedLines)
                        throw new IOException(IncompleteMessage);
                    _ = _streams.Value;
                    summaryWriter = CreateOutput(SummaryFile);
                    _summaryOpened = true;
                }
                await using var writer = summaryWriter;
                await writer.WriteAsync(json.AsMemory(), cancellationToken);
            }
            catch (Exception ex) when (_streams.IsValueCreated && (ex is IOException or UnauthorizedAccessException))
            {
                throw new IOException("Import summary could not be written. Existing files are never overwritten. " +
                    "Check the target before retrying the import.", ex);
            }

            // Log completion to progress log
            var status = result.Success ? "completed successfully" : "completed with errors";
            var unsent = result.RecordsNotAttempted + result.DeferredUpdatesNotAttempted;
            var uncertain = recordsUnconfirmed + deferredUpdatesUnconfirmed;
            var unsentText = unsent > 0 ? $", Not attempted: {unsent:N0}" : string.Empty;
            var incompleteText = recordsIncomplete > 0 ? $", Incomplete: {recordsIncomplete:N0}" : string.Empty;
            var uncertainText = uncertain > 0 ? $", Unconfirmed: {uncertain:N0} (verify before retrying)" : string.Empty;
            WriteProgress($"Import {status}. Duration: {result.Duration:hh\\:mm\\:ss}, Imported: {result.RecordsImported:N0}, Failed: {summary.RecordsFailed:N0}{incompleteText}{unsentText}{uncertainText}", completion: true);
        }

        /// <summary>
        /// Detects error patterns from the import result.
        /// </summary>
        private static System.Collections.Generic.Dictionary<string, int> DetectErrorPatterns(ImportResult result)
        {
            var patterns = new System.Collections.Generic.Dictionary<string, int>();

            foreach (var error in result.Errors)
            {
                var pattern = ErrorReportWriter.ClassifyError(error);
                if (!string.IsNullOrEmpty(pattern))
                {
                    patterns.TryGetValue(pattern, out var count);
                    patterns[pattern] = count + 1;
                }
            }

            return patterns;
        }

        // Called under either writer lock. Summary creation holds both.
        private void ThrowIfSummaryOpened()
        {
            if (_summaryOpened)
                throw new IOException("The report has been finalized. Use a new report manager and a fresh base path.");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ImportOutputManager));
        }

        private bool BeginDispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return false;

            // Drain writers that already passed their in-lock check, including any
            // first writer still opening the streams. Use the summary lock order.
            lock (_errorLock)
            lock (_progressLock)
            {
                return _streams.IsValueCreated;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (BeginDispose())
            {
                try { _streams.Value.Errors.Dispose(); }
                finally { _streams.Value.Progress.Dispose(); }
            }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (BeginDispose())
            {
                try { await _streams.Value.Errors.DisposeAsync(); }
                finally { await _streams.Value.Progress.DisposeAsync(); }
            }
        }

        /// <summary>
        /// Error line for JSON Lines format.
        /// </summary>
        private sealed class ErrorLine
        {
            [JsonPropertyName("phase")]
            public string Phase { get; set; } = string.Empty;

            [JsonPropertyName("entity")]
            public string? Entity { get; set; }

            [JsonPropertyName("recordId")]
            public Guid? RecordId { get; set; }

            [JsonPropertyName("recordIndex")]
            public int? RecordIndex { get; set; }

            [JsonPropertyName("isUnconfirmed")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public bool IsUnconfirmed { get; set; }

            [JsonPropertyName("operation")]
            public string? Operation { get; set; }

            [JsonPropertyName("errorCode")]
            public int? ErrorCode { get; set; }

            [JsonPropertyName("message")]
            public string Message { get; set; } = string.Empty;

            [JsonPropertyName("pattern")]
            public string? Pattern { get; set; }

            [JsonPropertyName("timestamp")]
            public DateTime Timestamp { get; set; }

            [JsonPropertyName("diagnostics")]
            public System.Collections.Generic.IReadOnlyList<Dataverse.BulkOperations.BatchFailureDiagnostic>? Diagnostics { get; set; }

            [JsonPropertyName("refusedBatch")]
            public Dataverse.BulkOperations.RefusedBatch? RefusedBatch { get; set; }
        }

        /// <summary>
        /// Summary report structure.
        /// </summary>
        private sealed class ImportSummary
        {
            [JsonPropertyName("generatedAt")]
            public DateTime GeneratedAt { get; set; }

            [JsonPropertyName("sourceFile")]
            public string? SourceFile { get; set; }

            [JsonPropertyName("targetEnvironment")]
            public string? TargetEnvironment { get; set; }

            [JsonPropertyName("executionContext")]
            public ImportExecutionContext? ExecutionContext { get; set; }

            [JsonPropertyName("success")]
            public bool Success { get; set; }

            [JsonPropertyName("duration")]
            public TimeSpan Duration { get; set; }

            [JsonPropertyName("tiersProcessed")]
            public int TiersProcessed { get; set; }

            [JsonPropertyName("sourceRecordCount")]
            public int SourceRecordCount { get; set; }

            [JsonPropertyName("recordsImported")]
            public int RecordsImported { get; set; }

            [JsonPropertyName("recordsUpdated")]
            public int RecordsUpdated { get; set; }

            [JsonPropertyName("recordsUnconfirmed")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public int RecordsUnconfirmed { get; set; }

            [JsonPropertyName("deferredUpdatesUnconfirmed")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public int DeferredUpdatesUnconfirmed { get; set; }

            [JsonPropertyName("recordsNotAttempted")]
            public int? RecordsNotAttempted { get; set; }

            [JsonPropertyName("deferredUpdatesNotAttempted")]
            public int? DeferredUpdatesNotAttempted { get; set; }

            [JsonPropertyName("recordsFailed")]
            public int RecordsFailed { get; set; }

            /// <summary>Written records that missed a later step. They are also in recordsImported.</summary>
            [JsonPropertyName("recordsIncomplete")]
            public int? RecordsIncomplete { get; set; }

            [JsonPropertyName("relationshipsProcessed")]
            public int? RelationshipsProcessed { get; set; }

            /// <summary>All withheld links, including expected skips.</summary>
            [JsonPropertyName("relationshipsSkipped")]
            public int? RelationshipsSkipped { get; set; }

            [JsonPropertyName("relationshipsFailed")]
            public int? RelationshipsFailed { get; set; }

            [JsonPropertyName("recordsPerSecond")]
            public double RecordsPerSecond { get; set; }

            [JsonPropertyName("errorPatterns")]
            public System.Collections.Generic.Dictionary<string, int>? ErrorPatterns { get; set; }

            [JsonPropertyName("entities")]
            public List<EntitySummary>? Entities { get; set; }

            [JsonPropertyName("phaseTiming")]
            public PhaseTiming? PhaseTiming { get; set; }

            [JsonPropertyName("poolStatistics")]
            public PoolStatisticsSummary? PoolStatistics { get; set; }

            [JsonPropertyName("warnings")]
            public List<WarningSummary>? Warnings { get; set; }
        }

        /// <summary>
        /// Warning item for summary report.
        /// </summary>
        private sealed class WarningSummary
        {
            [JsonPropertyName("code")]
            public string Code { get; set; } = string.Empty;

            [JsonPropertyName("entity")]
            public string? Entity { get; set; }

            [JsonPropertyName("message")]
            public string Message { get; set; } = string.Empty;

            [JsonPropertyName("impact")]
            public string? Impact { get; set; }
        }

        /// <summary>
        /// Pool statistics for summary report.
        /// </summary>
        private sealed class PoolStatisticsSummary
        {
            [JsonPropertyName("requestsServed")]
            public long RequestsServed { get; set; }

            [JsonPropertyName("throttleEvents")]
            public long ThrottleEvents { get; set; }

            [JsonPropertyName("totalBackoffTime")]
            public TimeSpan TotalBackoffTime { get; set; }

            [JsonPropertyName("retriesAttempted")]
            public long RetriesAttempted { get; set; }

            [JsonPropertyName("retriesSucceeded")]
            public long RetriesSucceeded { get; set; }
        }

        /// <summary>
        /// Phase timing breakdown for summary report.
        /// </summary>
        private sealed class PhaseTiming
        {
            [JsonPropertyName("entityImport")]
            public TimeSpan EntityImport { get; set; }

            [JsonPropertyName("deferredFields")]
            public TimeSpan DeferredFields { get; set; }

            [JsonPropertyName("relationships")]
            public TimeSpan Relationships { get; set; }
        }

        /// <summary>
        /// Per-entity breakdown for summary report.
        /// </summary>
        private sealed class EntitySummary
        {
            [JsonPropertyName("entity")]
            public string Entity { get; set; } = string.Empty;

            [JsonPropertyName("tier")]
            public int Tier { get; set; }

            /// <summary>True for a table marked skip. An empty table has no such mark and a record count of 0.</summary>
            [JsonPropertyName("skipped")]
            public bool? Skipped { get; set; }

            [JsonPropertyName("recordCount")]
            public int RecordCount { get; set; }

            [JsonPropertyName("successCount")]
            public int SuccessCount { get; set; }

            [JsonPropertyName("unconfirmedCount")]
            public int? UnconfirmedCount { get; set; }

            [JsonPropertyName("notAttemptedCount")]
            public int? NotAttemptedCount { get; set; }

            [JsonPropertyName("failureCount")]
            public int FailureCount { get; set; }

            [JsonPropertyName("createdCount")]
            public int? CreatedCount { get; set; }

            [JsonPropertyName("updatedCount")]
            public int? UpdatedCount { get; set; }

            [JsonPropertyName("duration")]
            public TimeSpan Duration { get; set; }

            [JsonPropertyName("recordsPerSecond")]
            public double RecordsPerSecond { get; set; }
        }

        /// <summary>
        /// Custom TimeSpan converter for JSON serialization.
        /// Serializes as ISO 8601 duration string.
        /// </summary>
        private sealed class TimeSpanConverter : JsonConverter<TimeSpan>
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
