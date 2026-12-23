using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Processes file column data after record import.
    /// Uploads binary file data to Dataverse via chunked transfer (4MB blocks).
    /// This runs as Phase 4.5, after M2M relationships and before state transitions are finalized.
    /// </summary>
    internal class FileColumnProcessor : IImportPhaseProcessor
    {
        private readonly FileColumnTransferHelper _transferHelper;
        private readonly ILogger<FileColumnProcessor>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="FileColumnProcessor"/> class.
        /// </summary>
        /// <param name="transferHelper">The file column transfer helper for chunked uploads.</param>
        public FileColumnProcessor(FileColumnTransferHelper transferHelper)
        {
            _transferHelper = transferHelper ?? throw new ArgumentNullException(nameof(transferHelper));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="FileColumnProcessor"/> class.
        /// </summary>
        /// <param name="transferHelper">The file column transfer helper for chunked uploads.</param>
        /// <param name="logger">The logger.</param>
        public FileColumnProcessor(FileColumnTransferHelper transferHelper, ILogger<FileColumnProcessor>? logger)
            : this(transferHelper)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public string PhaseName => "File Column Upload";

        /// <inheritdoc />
        public Task<PhaseResult> ProcessAsync(
            ImportContext context,
            CancellationToken cancellationToken) =>
            ProcessAsync(context, new List<MigrationError>(), cancellationToken);

        // The importer needs the settled errors even if a reporting callback
        // interrupts this phase before it can return its PhaseResult.
        // An exception thrown by the progress observer or the error callback is recorded, by reference,
        // in context.ObserverFailures (notifications go through the internal context.TrackedProgress;
        // context.Progress stays the caller's reporter), so the importer can tell that origin apart
        // without inspecting the exception's type or message.
        internal async Task<PhaseResult> ProcessAsync(
            ImportContext context,
            List<MigrationError> errors,
            CancellationToken cancellationToken)
        {
            if (context.Data.FileData.Count == 0)
            {
                _logger?.LogDebug("No file column data to process");
                return PhaseResult.Skipped();
            }

            var stopwatch = Stopwatch.StartNew();
            var successCount = 0;
            var failureCount = 0;

            context.TrackedProgress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Importing,
                Message = "Uploading file column data..."
            });

            foreach (var (entityName, fileDataList) in context.Data.FileData)
            {
                foreach (var fileData in fileDataList)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Map source record ID to target record ID
                    if (context.WrittenRecords != null && !context.WrittenRecords.Contains(entityName, fileData.RecordId)
                        && context.Data.EntityData.TryGetValue(entityName, out var rows)
                        && rows.Any(row => row.Id == fileData.RecordId))
                    {
                        continue;
                    }
                    if (!context.TryGetWrittenId(entityName, fileData.RecordId, out var targetRecordId))
                    {
                        _logger?.LogWarning(
                            "No ID mapping found for file column upload: {Entity}/{RecordId}/{Field}",
                            entityName, fileData.RecordId, fileData.FieldName);

                        failureCount++;
                        errors.Add(new MigrationError
                        {
                            Phase = MigrationPhase.ProcessingFiles,
                            EntityLogicalName = entityName,
                            RecordId = fileData.RecordId,
                            Message = $"No ID mapping for file column '{fileData.FieldName}' upload — record may not have been imported"
                        });
                        ReportError(context, errors[^1]);
                        if (context.Options.ContinueOnError)
                            continue;

                        var stop = new InvalidOperationException(
                            $"No ID mapping found for {entityName}/{fileData.RecordId}. Cannot upload file column '{fileData.FieldName}'.");
                        context.RejectionStop = stop;
                        throw stop;
                    }

                    var started = false;
                    IPooledClient? client = null;
                    try
                    {
                        client = await _transferHelper.GetClientAsync(cancellationToken).ConfigureAwait(false);
                        started = true;
                        context.FileUploads.Start();
                        await FileColumnTransferHelper.UploadAsync(
                            client,
                            entityName,
                            targetRecordId,
                            fileData.FieldName,
                            fileData.Data,
                            fileData.FileName,
                            fileData.MimeType,
                            cancellationToken).ConfigureAwait(false);

                        context.FileUploads.Settle();
                        successCount++;

                        _logger?.LogDebug(
                            "Uploaded file column {Field} for {Entity}/{RecordId} ({Size} bytes)",
                            fileData.FieldName, entityName, targetRecordId, fileData.Data.Length);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger?.LogWarning(ex,
                            "Failed to upload file column {Field} for {Entity}/{RecordId}",
                            fileData.FieldName, entityName, targetRecordId);

                        if (!started)
                            context.FileUploads.Start();
                        context.FileUploads.Settle();
                        failureCount++;
                        var error = new MigrationError
                        {
                            Phase = MigrationPhase.ProcessingFiles,
                            EntityLogicalName = entityName,
                            RecordId = fileData.RecordId,
                            Message = $"File column '{fileData.FieldName}' upload failed: " +
                                ConnectionStringRedactor.RedactExceptionMessage(ex.Message)
                        };
                        errors.Add(error);
                        ReportError(context, error);

                        if (!context.Options.ContinueOnError)
                        {
                            context.RejectionStop = ex;
                            throw;
                        }
                    }
                    finally
                    {
                        if (client != null)
                            await ClientRelease.ReleaseAsync(client, _logger).ConfigureAwait(false);
                    }
                }
            }

            stopwatch.Stop();
            var totalProcessed = successCount + failureCount;

            _logger?.LogInformation(
                "File column upload complete: {Success} succeeded, {Failed} failed in {Duration}",
                successCount, failureCount, stopwatch.Elapsed);

            // Every rejection is already in errors and was passed to the error callback. If the observer
            // throws here, the importer recognizes the exception through context.ObserverFailures.
            context.TrackedProgress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Importing,
                Message = $"File column upload: {successCount} succeeded, {failureCount} failed"
            });

            return new PhaseResult
            {
                Success = failureCount == 0,
                RecordsProcessed = totalProcessed,
                SuccessCount = successCount,
                FailureCount = failureCount,
                Duration = stopwatch.Elapsed,
                Errors = errors
            };
        }

        // The rejection is already in errors. A callback failure propagates unchanged; the importer
        // recognizes it by reference, recovers the rejection and rethrows the same exception.
        private static void ReportError(ImportContext context, MigrationError error)
        {
            if (context.Options.ErrorCallback is not { } callback)
                return;

            if (context.ObserverFailures is { } observers)
                observers.Observe(() => callback(error), ObserverSource.ErrorCallback);
            else
                callback(error);
        }
    }
}
