using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Internal;
using PPDS.Migration.Analysis;
using PPDS.Migration.Constants;
using PPDS.Migration.DependencyInjection;
using PPDS.Migration.Formats;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Tiered importer that respects dependency order.
    /// Orchestrates the import pipeline: entity import, deferred fields, and relationships.
    /// </summary>
    internal class TieredImporter : IImporter
    {
        private readonly IDataverseConnectionPool _connectionPool;
        private readonly IBulkOperationExecutor _bulkExecutor;
        private readonly ICmtDataReader _dataReader;
        private readonly IDependencyGraphBuilder _graphBuilder;
        private readonly IExecutionPlanBuilder _planBuilder;
        private readonly ISchemaValidator _schemaValidator;
        private readonly DeferredFieldProcessor _deferredFieldProcessor;
        private readonly RelationshipProcessor _relationshipProcessor;
        private readonly BulkOperationProber _prober;
        private readonly IReadOnlyList<IRecordFilter> _recordFilters;
        private readonly IReadOnlyList<IRecordTransformer> _recordTransformers;
        private readonly IReadOnlyList<IStateTransitionHandler> _stateTransitionHandlers;
        private readonly IReadOnlyList<IPostImportHandler> _postImportHandlers;
        private readonly StateTransitionProcessor? _stateTransitionProcessor;
        private readonly FileColumnProcessor? _fileColumnProcessor;
        private readonly ImportOptions _defaultOptions;
        private readonly ILogger<TieredImporter>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="TieredImporter"/> class.
        /// </summary>
        public TieredImporter(
            IDataverseConnectionPool connectionPool,
            IBulkOperationExecutor bulkExecutor,
            ICmtDataReader dataReader,
            IDependencyGraphBuilder graphBuilder,
            IExecutionPlanBuilder planBuilder,
            ISchemaValidator schemaValidator,
            DeferredFieldProcessor deferredFieldProcessor,
            RelationshipProcessor relationshipProcessor,
            BulkOperationProber prober)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _bulkExecutor = bulkExecutor ?? throw new ArgumentNullException(nameof(bulkExecutor));
            _dataReader = dataReader ?? throw new ArgumentNullException(nameof(dataReader));
            _graphBuilder = graphBuilder ?? throw new ArgumentNullException(nameof(graphBuilder));
            _planBuilder = planBuilder ?? throw new ArgumentNullException(nameof(planBuilder));
            _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
            _deferredFieldProcessor = deferredFieldProcessor ?? throw new ArgumentNullException(nameof(deferredFieldProcessor));
            _relationshipProcessor = relationshipProcessor ?? throw new ArgumentNullException(nameof(relationshipProcessor));
            _prober = prober ?? throw new ArgumentNullException(nameof(prober));
            _recordFilters = Array.Empty<IRecordFilter>();
            _recordTransformers = Array.Empty<IRecordTransformer>();
            _stateTransitionHandlers = Array.Empty<IStateTransitionHandler>();
            _postImportHandlers = Array.Empty<IPostImportHandler>();
            _defaultOptions = new ImportOptions();
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="TieredImporter"/> class.
        /// </summary>
        public TieredImporter(
            IDataverseConnectionPool connectionPool,
            IBulkOperationExecutor bulkExecutor,
            ICmtDataReader dataReader,
            IDependencyGraphBuilder graphBuilder,
            IExecutionPlanBuilder planBuilder,
            ISchemaValidator schemaValidator,
            DeferredFieldProcessor deferredFieldProcessor,
            RelationshipProcessor relationshipProcessor,
            BulkOperationProber prober,
            IEnumerable<IRecordFilter>? recordFilters = null,
            IEnumerable<IRecordTransformer>? recordTransformers = null,
            IEnumerable<IStateTransitionHandler>? stateTransitionHandlers = null,
            IEnumerable<IPostImportHandler>? postImportHandlers = null,
            StateTransitionProcessor? stateTransitionProcessor = null,
            FileColumnProcessor? fileColumnProcessor = null,
            IOptions<MigrationOptions>? migrationOptions = null,
            IPluginStepManager? pluginStepManager = null,
            ILogger<TieredImporter>? logger = null)
            : this(connectionPool, bulkExecutor, dataReader, graphBuilder, planBuilder,
                   schemaValidator, deferredFieldProcessor, relationshipProcessor, prober)
        {
            _recordFilters = recordFilters?.ToList() ?? (IReadOnlyList<IRecordFilter>)Array.Empty<IRecordFilter>();
            _recordTransformers = recordTransformers?.ToList() ?? (IReadOnlyList<IRecordTransformer>)Array.Empty<IRecordTransformer>();
            _stateTransitionHandlers = stateTransitionHandlers?.ToList() ?? (IReadOnlyList<IStateTransitionHandler>)Array.Empty<IStateTransitionHandler>();
            _postImportHandlers = postImportHandlers?.ToList() ?? (IReadOnlyList<IPostImportHandler>)Array.Empty<IPostImportHandler>();
            _stateTransitionProcessor = stateTransitionProcessor;
            _fileColumnProcessor = fileColumnProcessor;
            _defaultOptions = migrationOptions?.Value.Import ?? new ImportOptions();
            // Retain the constructor signature for SDK callers. Imports never edit shared steps.
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<ImportResult> ImportAsync(
            string dataPath,
            ImportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default)
        {
            ImportPlanGuard.ValidateMode((options ?? _defaultOptions).Mode);
            progress ??= IProgressReporter.Silent;

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = "Reading data archive..."
            });

            var data = await _dataReader.ReadAsync(dataPath, progress, cancellationToken).ConfigureAwait(false);

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = "Building dependency graph..."
            });

            var graph = _graphBuilder.Build(data.Schema);
            var plan = _planBuilder.Build(graph, data.Schema);

            return await ImportCoreAsync(data, plan, options, progress, cancellationToken, fromArchive: true).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public Task<ImportResult> ImportAsync(
            MigrationData data,
            ExecutionPlan plan,
            ImportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default) =>
            ImportCoreAsync(data, plan, options, progress, cancellationToken, fromArchive: false);

        private async Task<ImportResult> ImportCoreAsync(MigrationData data, ExecutionPlan plan,
            ImportOptions? options, IProgressReporter? progress, CancellationToken cancellationToken, bool fromArchive)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (plan == null) throw new ArgumentNullException(nameof(plan));

            progress ??= IProgressReporter.Silent;
            options ??= _defaultOptions;
            ImportPlanGuard.ValidateSchema(data.Schema, options);
            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var scheduled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in plan.Tiers.SelectMany(tier => tier.Entities))
                if (!scheduled.Add(name))
                    throw new ImportRefusedException("DuplicateTable", $"Table '{name}' occurs more than once in the execution plan.");
            foreach (var table in data.Schema.Entities)
            {
                if (!tables.Add(table.LogicalName))
                    throw new ImportRefusedException("DuplicateTable", $"Duplicate table '{table.LogicalName}' in import schema.");
                if (table.ImportMode != ImportMode.Skip && !data.EntityData.ContainsKey(table.LogicalName))
                    throw new ImportRefusedException("MissingTable",
                        $"The archive's schema lists table '{table.LogicalName}', but its data does not include the table. Nothing " +
                        "was imported. Export the archive again. If the table is meant to be left out, remove it from the " +
                        "schema, mark it importMode=\"skip\", or supply it with an empty records element.");
            }

            foreach (var name in scheduled)
            {
                if (!tables.Contains(name))
                    throw new ImportRefusedException("MissingSchema", $"No schema for planned table '{name}'.");
            }

            var dateShift = DateShiftPlan.Resolve(data, DateTime.UtcNow);

            if (options.ImpersonateOwners && options.UserMappings == null)
            {
                throw new InvalidOperationException(
                    "ImpersonateOwners requires UserMappings to be configured. " +
                    "Provide a user mapping file with source-to-target user ID mappings.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidArguments" } };
            }

            await ImportPlanGuard.EnsureNoElasticTablesAsync(data.Schema, _connectionPool, cancellationToken: cancellationToken).ConfigureAwait(false);

            var stopwatch = Stopwatch.StartNew();
            var idMappings = new IdMappingCollection();
            var entityResults = new ConcurrentBag<EntityImportResult>();
            // In the order they were reported, so that the first one is the same in the log and in the result (#2127).
            var errors = new ConcurrentQueue<MigrationError>();
            var warnings = new WarningCollector();

            _logger?.LogInformation("Starting tiered import: {Tiers} tiers, {Records} records",
                plan.TierCount, data.TotalRecordCount);

            // Load and validate schema
            var targetFieldMetadata = await ValidateSchemaAndHandleMissingColumnsAsync(
                data, options, progress, warnings, cancellationToken).ConfigureAwait(false);

            // Only the target says which lookups Dataverse requires, and that decides the order within a cycle.
            // Rebuild only our own plan. The archive's schema and a caller's plan stay as they are.
            if (fromArchive && LookupSchedule.ApplyTargetRequirements(data.Schema, targetFieldMetadata) is { } revised)
                plan = _planBuilder.Build(_graphBuilder.Build(revised), revised);

            if (options.UserMappings?.IdentityConflicts.Count > 0)
            {
                options = await IdentityConflictGuard.ResolveAsync(data, plan, options, targetFieldMetadata,
                    _schemaValidator, _recordFilters, _connectionPool, cancellationToken).ConfigureAwait(false);
            }

            // context.Progress is the caller's reporter itself. Only the file, state-transition and
            // relationship notifications and Complete go through context.TrackedProgress, which records, by
            // reference, what the observer throws. Receipts and Error use the caller's reporter directly.
            var observers = new ObserverFailureTracker();
            var relationshipOutcomes = new RelationshipTally();
            var deferredOutcomes = new DeferredTally();

            // Create shared import context for phase processors
            var context = new ImportContext(data, plan, options, idMappings, targetFieldMetadata, progress)
            {
                OutputManager = options.OutputManager,
                Warnings = warnings,
                WrittenRecords = new WrittenRecordSet(),
                DateShift = dateShift,
                ObserverFailures = observers,
                RelationshipOutcomes = relationshipOutcomes,
                DeferredOutcomes = deferredOutcomes
            };

            context.Lookups = new LookupSchedule(context,
                reference => RemapUser(reference, options),
                field => options.StripOwnerFields && IsOwnerField(field),
                (table, field, mode) => _schemaValidator.ShouldIncludeField(
                    field, mode, targetFieldMetadata.GetFieldsForEntity(table), out _),
                cancellationToken);

            // Only the lookup schedule knows whether a record's currency is in the write that carries its amounts.
            await DecimalPlacesGuard.EnsureKeptAsync(context, _schemaValidator, _connectionPool, cancellationToken).ConfigureAwait(false);

            WarnSkipUpdateIgnored(data.Schema, options, warnings, progress);

            // Opening the report set can fail. Do it after validation and before changing the target.
            options.OutputManager?.BeginImport();

            // Retain completed phase outcomes if a later callback or checkpoint fails.
            var finalNoticeSent = false;
            void NotifyInterrupted()
            {
                if (!finalNoticeSent)
                    TryNotify(() => progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Finalizing, Message = "Import interrupted"
                    }));
            }
            var completedTiers = 0;
            var stoppedDuringWrites = false;
            PhaseResult? deferredResult = null;
            PhaseResult? relationshipResult = null;
            var fileErrors = new List<MigrationError>();
            var fileWarningAdded = false;
            var fileErrorsRecorded = false;
            var statusReasonsReturned = false;
            var stateChangesReturned = false;
            Queue<(IPostImportHandler Handler, string Table)>? handlerWork = null;
            var step = LaterStep.None;

            // One warning per import, without file names, ids or messages. It is recorded when the
            // file phase ends so a later summary, cancellation or cleanup failure still carries it.
            void AddFileUploadWarning()
            {
                if (fileWarningAdded || fileErrors.Count == 0)
                    return;
                fileWarningAdded = true;
                warnings.AddWarning(new ImportWarning
                {
                    Code = "FILE_UPLOAD_FAILED",
                    Message = $"File upload failed for {fileErrors.Count} file(s). Verify the target before retrying."
                });
            }

            // A file that was not uploaded leaves its record incomplete, so its error counts like any other (#1945).
            void RecordFileErrors()
            {
                if (fileErrorsRecorded)
                    return;
                fileErrorsRecorded = true;
                foreach (var error in fileErrors)
                    errors.Enqueue(error);
                AddFileUploadWarning();
            }

            // Keep every error of the phase before a callback can fail.
            void ReportPhaseErrors(PhaseResult phase)
            {
                foreach (var error in phase.Errors)
                    errors.Enqueue(error);
                if (options.ErrorCallback is not { } callback)
                    return;
                foreach (var error in phase.Errors)
                    observers.Observe(() => callback(error), ObserverSource.ErrorCallback);
            }

            // A handler that cannot say which tables it handles must not replace the failure that stopped the import.
            Queue<(IPostImportHandler Handler, string Table)> HandlerWorkLeft()
            {
                if (handlerWork == null)
                {
                    handlerWork = new();
                    TryNotify(() => AddHandlerWork(handlerWork, data));
                }
                return handlerWork;
            }

            // Once, after the last write that can carry a user. An interrupted import reports what it wrote until then.
            var userFallbacksReported = false;
            void ReportUserFallbacks(bool unwinding = false)
            {
                if (userFallbacksReported)
                    return;
                userFallbacksReported = true;
                var found = context.UserFallbacks.Warnings(context.WrittenRecords!, entityResults)
                    .Concat(StateNotSetWarnings(context))
                    .Concat(context.CreateDefaults.Warnings(entityResults)).ToArray();
                foreach (var warning in found)
                    warnings.AddWarning(warning);
                foreach (var warning in found)
                {
                    var notice = new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Importing,
                        Message = $"Warning: {warning.Entity}: {warning.Message}"
                    };
                    if (unwinding)
                        TryNotify(() => progress.Report(notice));
                    else
                        progress.Report(notice);
                }
            }

            ImportResult InterruptedResult(Exception exception, bool streamFailed, bool observerFailed = false)
            {
                ReportUserFallbacks(unwinding: true);

                // The errors that name what a phase was refused when it stopped (#1945). They replace the row for the
                // exception, which would not name the table and record. File errors were passed to the callback already.
                var stoppedByRejection = ReferenceEquals(context.RejectionStop, exception);
                IReadOnlyList<MigrationError>? rejections = null;

                // Recover the file errors when the file phase did not return.
                RecordFileErrors();
                if (stoppedByRejection && step == LaterStep.Files)
                    rejections = Array.Empty<MigrationError>();

                // State changes refused before the phase stopped keep their errors. Once it returned, they are in errors.
                if (step == LaterStep.StatusReasons && !statusReasonsReturned)
                {
                    foreach (var error in context.StatusReasons.Errors)
                        errors.Enqueue(error);
                }
                if (step == LaterStep.StateChanges && !stateChangesReturned)
                {
                    foreach (var error in context.StateChanges.Errors)
                        errors.Enqueue(error);
                }

                // Associations settled before a report write failure, an observer failure or a
                // cancellation stopped the relationship phase keep their counts, in the phase's units.
                // A rejected link that stopped the phase keeps them too, and is listed by name (#1945).
                var relationships = relationshipResult;
                if (relationships == null && step == LaterStep.Associations)
                {
                    relationships = relationshipOutcomes.Snapshot();
                    foreach (var error in relationships.Errors)
                        errors.Enqueue(error);
                    if (stoppedByRejection)
                        rejections = relationships.Errors;
                }

                // Deferred updates confirmed before the deferred phase stopped keep their count, whatever stopped it,
                // and the unresolved lookups it had already found (with ContinueOnError) keep their errors, once.
                // The phase never returned, so ErrorCallback was not called for them and is not called now. Once the
                // phase has returned, its own result and the rows already added are used instead. The phase marks two
                // strict stops by reference: an ordinary client release failure after a confirmed update, whose error
                // row is then a diagnostic rather than a failed record (#2218), and an ordinary rejection (#1945).
                var deferred = deferredResult;
                var markedDeferredStop = deferred == null && deferredOutcomes.IsMarkedStop(exception);
                if (deferred == null && step == LaterStep.DeferredLookups)
                {
                    deferred = deferredOutcomes.Snapshot();
                    foreach (var error in deferred.Errors)
                        errors.Enqueue(error);
                    if (markedDeferredStop && !deferredOutcomes.IsCleanupStop(exception))
                        rejections = deferred.Errors;
                }

                return BuildFailureResult(
                    completedTiers, stoppedDuringWrites, entityResults, errors, warnings,
                    data.TotalRecordCount, stopwatch.Elapsed,
                    deferred, relationships, exception, streamFailed, options, progress,
                    observerFailed,
                    cleanupDiagnostic: markedDeferredStop && deferredOutcomes.IsCleanupStop(exception),
                    rejections, rejection: step == LaterStep.Files && stoppedByRejection ? fileErrors[^1]
                        : rejections?.LastOrDefault(e => e.IsRecordFailure || e.Phase == MigrationPhase.ProcessingRelationships));
            }

            try
            {
                // Phase 1: Process tiers
                var teamReferences = new ConcurrentBag<TeamReferenceTally>();
                Func<string[]>? accountForTheRest = null;
                try
                {
                    await ProcessTiersAsync(
                        context, entityResults, errors, warnings, teamReferences,
                        () => completedTiers++, account => accountForTheRest = account, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var cancelled = ex is OperationCanceledException;
                    if (!cancelled)
                    {
                        stoppedDuringWrites = true;
                        // The failure result carries the warning too. A progress observer failing
                        // while this exception unwinds must not replace it.
                        ReportUnwrittenTeamReferences(teamReferences, context, warnings, unwinding: true);
                    }
                    var notReached = Array.Empty<string>();
                    TryNotify(() => notReached = accountForTheRest?.Invoke() ?? notReached);
                    ReportStopDuringWrites(notReached, entityResults, context, warnings, cancelled);
                    throw;
                }
                var totalImported = entityResults.Sum(r => r.SuccessCount);
                var phase1Duration = stopwatch.Elapsed;

                ReportUnwrittenTeamReferences(teamReferences, context, warnings);

                // Phase 2: Process deferred fields
                step = LaterStep.DeferredLookups;
                context.OutputManager?.LogProgress("Starting deferred fields phase");
                deferredResult = await _deferredFieldProcessor.ProcessAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                var phase2Duration = deferredResult.Duration;

                // Records that failed because a deferred lookup could not be resolved
                // Capture the phase outcome before any progress or error sink can fail.
                foreach (var error in deferredResult.Errors)
                    errors.Enqueue(error);

                ReportUserFallbacks();

                if (options.ErrorCallback is { } reportError)
                {
                    foreach (var error in deferredResult.Errors)
                        reportError(error);
                }

                // Phase 2.5: Upload file column data (before state transitions —
                // records must still be mutable; closed/inactive records reject file uploads)
                step = LaterStep.Files;
                PhaseResult fileColumnResult;
                if (_fileColumnProcessor != null && data.FileData.Count > 0)
                {
                    context.OutputManager?.LogProgress("Starting file column upload phase");
                    fileColumnResult = await _fileColumnProcessor.ProcessAsync(context, fileErrors, cancellationToken)
                        .ConfigureAwait(false);
                    RecordFileErrors();
                    if (fileErrors.Count > 0)
                        observers.MarkFileRejectionSettled();
                }
                else
                {
                    fileColumnResult = PhaseResult.Skipped();
                }

                // Phase 3a: Set the status reasons of active records, before a state change makes another record read-only
                step = LaterStep.StatusReasons;
                if (!context.ActiveStatusReasons.IsEmpty)
                    observers.Observe(() => context.OutputManager?.LogProgress("Starting status reasons phase"),
                        ObserverSource.Progress);
                var statusReasonResult = await new StatusReasonProcessor(_connectionPool, _prober, _logger)
                    .ProcessAsync(context, cancellationToken).ConfigureAwait(false);
                statusReasonsReturned = true;
                ReportPhaseErrors(statusReasonResult);

                // Phase 3b: Process state transitions
                step = LaterStep.StateChanges;
                PhaseResult stateTransitionResult;
                if (_stateTransitionProcessor != null)
                {
                    observers.Observe(() => context.OutputManager?.LogProgress("Starting state transitions phase"),
                        ObserverSource.Progress);
                    stateTransitionResult = await _stateTransitionProcessor.ProcessAsync(context, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    stateTransitionResult = PhaseResult.Skipped();
                }

                stateChangesReturned = true;
                ReportPhaseErrors(stateTransitionResult);

                // Run post-import handlers after state transitions
                step = LaterStep.PostImportHandlers;
                var handlerErrors = new List<MigrationError>();
                handlerWork = new();
                AddHandlerWork(handlerWork, data);
                // A table stays in the queue until its handler is done, so an interrupted import knows what is left.
                while (handlerWork.TryPeek(out var work))
                {
                    var (handler, table) = work;
                    if (context.IdMappings.GetMappingsForEntity(table)?.Count > 0)
                    {
                        try
                        {
                            await handler.ExecuteAsync(table, context, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        // This import's own report-write failure is not a handler failure. It stops
                        // the import with the report handling, with or without a file rejection.
                        catch (Exception ex) when (ex is not OperationCanceledException &&
                                                   options.OutputManager?.IdentifyWriteFailure(ex) == null)
                        {
                            _logger?.LogWarning(ex,
                                "Post-import handler {Handler} failed for entity {Entity}",
                                handler.GetType().Name, table);
                            context.HandlerErrors.Enqueue(new MigrationError
                            {
                                Phase = MigrationPhase.ProcessingStateTransitions,
                                EntityLogicalName = table,
                                Message = $"{handler.GetType().Name} failed after the records were written: " +
                                    ConnectionStringRedactor.RedactExceptionMessage(ex.Message)
                            });
                        }
                        finally
                        {
                            while (context.HandlerErrors.TryDequeue(out var error))
                            {
                                handlerErrors.Add(error);
                                errors.Enqueue(error);
                            }
                        }
                    }
                    handlerWork.Dequeue();
                    context.Publications = new StepTally();
                }
                if (options.ErrorCallback is { } reportHandlerError)
                {
                    foreach (var error in handlerErrors)
                        observers.Observe(() => reportHandlerError(error), ObserverSource.ErrorCallback);
                }

                // Phase 4: Process M2M relationships
                step = LaterStep.Associations;
                observers.Observe(() => context.OutputManager?.LogProgress("Starting M2M relationships phase"),
                    ObserverSource.Progress);
                relationshipResult = await _relationshipProcessor.ProcessAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                var phase4Duration = relationshipResult.Duration;
                ReportPhaseErrors(relationshipResult);

                stopwatch.Stop();

                _logger?.LogInformation("Import phases processed: {Records} imported, {Deferred} deferred, {Transitions} transitions, {M2M} relationships, {Files} files in {Duration}",
                    totalImported, deferredResult.SuccessCount, stateTransitionResult.SuccessCount, relationshipResult.SuccessCount, fileColumnResult.SuccessCount, stopwatch.Elapsed);

                finalNoticeSent = true;
                try
                {
                    context.TrackedProgress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.Finalizing, Message = "Import phases finished"
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not System.IO.IOException
                    && options.OutputManager?.IdentifyWriteFailure(ex) == null)
                {
                    _logger?.LogWarning(ex, "Could not report the end of import processing");
                }

                // Complete goes through the internal tracked reporter, so a failure there is recognized
                // like any other observer failure after a file rejection.
                return BuildImportResult(
                    completedTiers, entityResults, errors, warnings,
                    totalImported, data.TotalRecordCount, CountSkipTableRecords(data), deferredResult, stateTransitionResult, relationshipResult,
                    fileColumnResult.FailureCount + statusReasonResult.FailureCount + handlerErrors.Count, data,
                    stopwatch.Elapsed, phase1Duration, phase2Duration, phase4Duration,
                    options, context.TrackedProgress);
            }
            catch (OperationCanceledException cancellation)
            {
                stopwatch.Stop();
                NotifyInterrupted();
                if (step != LaterStep.None && !finalNoticeSent)
                    ReportStepsNotDone(step, context, warnings, HandlerWorkLeft(), cancelled: true);
                // Do not write an error row for cancellation or replace the original exception.
                if (progress is IProgress<ImportResult> receiver)
                    TryNotify(() => receiver.Report(InterruptedResult(cancellation, streamFailed: false)));
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                NotifyInterrupted();
                _logger?.LogError(ex, "Import failed");
                // An unresolved lookup says this in its own message, and a stop while tables were written already did.
                if (step != LaterStep.None && !finalNoticeSent && ex is not UnresolvedLookupException)
                    ReportStepsNotDone(step, context, warnings, HandlerWorkLeft());

                if (ex is UnresolvedLookupException unresolved)
                {
                    foreach (var error in unresolved.Errors)
                        errors.Enqueue(error);
                }

                // ProcessTiersAsync can fail after completed entities have reported success.
                // Only those entity results are available when the tier total never returned.
                var writeFailure = options.OutputManager?.IdentifyWriteFailure(ex);
                // Classified where it was thrown, by reference, not by its type or message, and
                // independently of which stream (if any) the exception belongs to. Without a file
                // rejection nothing changes.
                var observerSource = fileErrors.Count > 0 ? observers.SourceOf(ex) : null;
                var result = InterruptedResult(ex, writeFailure != null, observerSource != null);
                // After a file rejection, an exception the file ErrorCallback threw is rethrown whatever it
                // is, including this import's own progress-log failure. This import's error-stream failure
                // is rethrown wherever it came from. Its progress-log failure from anywhere else returns
                // the failed result, which carries REPORT_INCOMPLETE.
                if (writeFailure is { ErrorStream: true } || observerSource == ObserverSource.ErrorCallback)
                {
                    // Preserve the SDK callback exception and let the CLI retain the completed work.
                    // A failed error callback is not called again; the same exception is rethrown once.
                    TryNotify(() => (progress as IProgress<ImportResult>)?.Report(result));
                    throw;
                }
                return result;
            }
        }

        /// <summary>
        /// Validates schema and handles missing columns based on options.
        /// </summary>
        private async Task<FieldMetadataCollection> ValidateSchemaAndHandleMissingColumnsAsync(
            MigrationData data,
            ImportOptions options,
            IProgressReporter progress,
            IWarningCollector warnings,
            CancellationToken cancellationToken)
        {
            var entityNames = data.Schema.Entities.Select(e => e.LogicalName).ToList();
            var targetFieldMetadata = await _schemaValidator.LoadTargetFieldMetadataAsync(
                entityNames, progress, cancellationToken).ConfigureAwait(false);

            var mismatchResult = _schemaValidator.DetectMissingColumns(data, targetFieldMetadata);
            if (!mismatchResult.HasMissingColumns)
            {
                return targetFieldMetadata;
            }

            if (!options.SkipMissingColumns)
            {
                _logger?.LogError("Schema mismatch detected: {Count} columns missing in target",
                    mismatchResult.TotalMissingCount);

                progress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Analyzing,
                    Message = $"Schema mismatch: {mismatchResult.TotalMissingCount} column(s) not found in target"
                });

                throw new SchemaMismatchException(
                    mismatchResult.BuildDetailedMessage(),
                    mismatchResult.MissingColumns.ToDictionary(x => x.Key, x => x.Value));
            }

            // SkipMissingColumns is true - log warnings and continue
            _logger?.LogWarning("Skipping {Count} columns not found in target environment",
                mismatchResult.TotalMissingCount);

            foreach (var (entity, columns) in mismatchResult.MissingColumns)
            {
                _logger?.LogWarning("Entity {Entity}: skipping columns [{Columns}]",
                    entity, string.Join(", ", columns));

                warnings.AddWarning(new ImportWarning
                {
                    Code = ImportWarningCodes.ColumnSkipped,
                    Entity = entity,
                    Message = $"Skipping columns not found in target: {string.Join(", ", columns)}",
                    Impact = $"{columns.Count} column(s) skipped"
                });
            }

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = $"Warning: Skipping {mismatchResult.TotalMissingCount} column(s) not found in target"
            });

            return targetFieldMetadata;
        }

        /// <summary>
        /// Warns before the first write that existing records are updated in the tables the package marks with the
        /// Configuration Migration Tool's "Do not update existing records".
        /// </summary>
        private static void WarnSkipUpdateIgnored(
            MigrationSchema schema, ImportOptions options, IWarningCollector warnings, IProgressReporter progress)
        {
            var tables = schema.Entities
                .Where(table => table.SkipUpdate && (table.ImportMode ?? options.Mode) is ImportMode.Upsert or ImportMode.Update)
                .Select(table => table.LogicalName).ToArray();
            if (tables.Length == 0)
                return;

            var message = $"The import does not apply the package's setting \"Do not update existing records\" (skipupdate). Records " +
                $"that already exist in the target will be updated in: {string.Join(", ", tables)}.";
            warnings.AddWarning(new ImportWarning
            {
                Code = ImportWarningCodes.SkipUpdateIgnored,
                Message = message,
                Impact = $"Existing records of {tables.Length} table(s) are updated"
            });
            progress.Report(new ProgressEventArgs { Phase = MigrationPhase.Analyzing, Message = $"Warning: {message}" });
        }

        private static IEnumerable<ImportWarning> StateNotSetWarnings(ImportContext context) =>
            from table in context.StatesNotSet
            where table.Value.NotSet > 0
            orderby table.Key
            select new ImportWarning
            {
                Code = ImportWarningCodes.StateNotSet,
                Entity = table.Key,
                Message = $"{table.Value.NotSet:N0} of {table.Value.Written:N0} written record(s) have a state in the source that the import " +
                    $"does not set ({table.Value.States}). " +
                    "New records have the state Dataverse gives a new record, and existing records kept theirs.",
                Impact = $"{table.Value.NotSet:N0} of {table.Value.Written:N0} record(s) may have another state than in the source"
            };

        /// <summary>
        /// Processes all tiers sequentially, importing entities within each tier in parallel. Without
        /// <see cref="ImportOptions.ContinueOnError"/>, no table is started once a table has a row that was rejected,
        /// never ran or has an unknown outcome. Tables of the same tier that are being written send no further batch;
        /// requests already sent finish.
        /// </summary>
        /// <remarks>
        /// <paramref name="setAccountForTheRest"/> receives a function to call if this method throws. It counts the rows of
        /// the tables that were not reached, and returns the names of all tables that were not started.
        /// </remarks>
        private async Task ProcessTiersAsync(
            ImportContext context,
            ConcurrentBag<EntityImportResult> entityResults,
            ConcurrentQueue<MigrationError> errors,
            IWarningCollector warnings,
            ConcurrentBag<TeamReferenceTally> teamReferences,
            Action tierCompleted,
            Action<Func<string[]>> setAccountForTheRest,
            CancellationToken cancellationToken)
        {
            var totalEntities = context.Data.EntityData.Count;
            var overallTotal = context.Data.TotalRecordCount;
            long overallProcessed = 0;
            var notStarted = new ConcurrentBag<string>();
            var reached = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

            // A table that is not started still accounts for its rows. Returns how many were not sent.
            int PublishNotStarted(string entityName, int tierNumber, IReadOnlyList<Entity> records)
            {
                var filtered = 0;
                foreach (var row in records)
                {
                    if (SkippedByFilter(entityName, row, context))
                    {
                        context.WrittenRecords!.MarkFiltered(entityName, row.Id);
                        filtered++;
                    }
                    else
                    {
                        context.WrittenRecords!.MarkNotStarted(entityName, row.Id);
                    }
                }

                var rows = records.Count - filtered;
                if (rows > 0) notStarted.Add(entityName);
                PublishResult(new EntityImportResult
                {
                    EntityLogicalName = entityName,
                    TierNumber = tierNumber,
                    SkippedCount = filtered,
                    PlannedWrites = rows,
                    NotAttemptedCount = rows,
                    Success = rows == 0
                });
                return rows;
            }

            void PublishResult(EntityImportResult result)
            {
                if (result.RejectedBeforeWrite.Count > 0)
                {
                    result.Errors = result.RejectedBeforeWrite.Concat(result.Errors).ToArray();
                    result.FailureCount += result.RejectedBeforeWrite.Count;
                    result.Success = false;
                }
                entityResults.Add(result);
                // Retain every outcome before a failing stream or callback can stop delivery.
                foreach (var error in result.Errors)
                    errors.Enqueue(error);
                if (context.Options.ErrorCallback is { } reportError)
                {
                    foreach (var error in result.Errors)
                        reportError(error);
                }
            }

            EntitySchema? SchemaOf(string entityName) => context.Data.Schema.Entities
                .FirstOrDefault(e => e.LogicalName.Equals(entityName, StringComparison.OrdinalIgnoreCase));

            // Publishes a table marked skip or without rows, and returns false for one that has rows to write.
            bool PublishNothingToWrite(string entityName, int tierNumber, out IReadOnlyList<Entity> records)
            {
                var skipped = SchemaOf(entityName)?.ImportMode == ImportMode.Skip;
                records = context.Data.EntityData.TryGetValue(entityName, out var rows) ? rows : Array.Empty<Entity>();
                if (!skipped && records.Count > 0)
                    return false;

                PublishResult(new EntityImportResult
                {
                    EntityLogicalName = entityName,
                    TierNumber = tierNumber,
                    TableSkipped = skipped,
                    SkippedCount = records.Count
                });
                return true;
            }

            void PublishWithoutStarting(string entityName, int tierNumber)
            {
                reached.TryAdd(entityName, 0);
                if (!PublishNothingToWrite(entityName, tierNumber, out var records))
                    PublishNotStarted(entityName, tierNumber, records);
            }

            string[] NotStartedTables() => notStarted.OrderBy(name => name, StringComparer.Ordinal).ToArray();

            setAccountForTheRest(() =>
            {
                foreach (var tier in context.Plan.Tiers)
                {
                    foreach (var entityName in tier.Entities.Where(name => !reached.ContainsKey(name)))
                        PublishWithoutStarting(entityName, tier.TierNumber);
                }

                return NotStartedTables();
            });

            foreach (var tier in context.Plan.Tiers)
            {
                if (context.WritesStopped)
                {
                    foreach (var entityName in tier.Entities)
                    {
                        PublishWithoutStarting(entityName, tier.TierNumber);
                    }

                    continue;
                }

                var tierStopwatch = Stopwatch.StartNew();
                var tierRecordsSuccess = 0L;
                var tierRecordsFailed = 0L;
                var tierRecordsNotAttempted = 0L;
                var tierUnconfirmed = 0L;

                context.OutputManager?.LogTierStart(tier.TierNumber, tier.Entities.ToArray());

                context.Progress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Importing,
                    TierNumber = tier.TierNumber,
                    TotalTiers = context.Plan.TierCount,
                    TotalEntities = totalEntities,
                    OverallProcessed = Interlocked.Read(ref overallProcessed),
                    OverallTotal = overallTotal,
                    Message = $"Processing tier {tier.TierNumber}: {string.Join(", ", tier.Entities)}"
                });

                ExceptionDispatchInfo? stop = null;
                await Parallel.ForEachAsync(
                    tier.Entities,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = context.Options.MaxParallelEntities,
                        CancellationToken = cancellationToken
                    },
                    async (entityName, ct) =>
                    {
                        reached.TryAdd(entityName, 0);
                        if (PublishNothingToWrite(entityName, tier.TierNumber, out var records))
                            return;

                        if (context.WritesStopped)
                        {
                            Interlocked.Add(ref tierRecordsNotAttempted, PublishNotStarted(entityName, tier.TierNumber, records));
                            return;
                        }

                        // Determine effective import mode for this entity
                        var effectiveMode = SchemaOf(entityName)?.ImportMode ?? context.Options.Mode;

                        context.Plan.DeferredFields.TryGetValue(entityName, out var deferredFields);
                        var entityFieldMetadata = context.TargetFieldMetadata.GetFieldsForEntity(entityName);

                        // Each parallel worker owns its result until completion or interruption.
                        // Parallel.ForEachAsync only rethrows one failure, so retain every worker's
                        // confirmed writes and errors here before sibling cancellation unwinds the tier.
                        var entityStopwatch = Stopwatch.StartNew();
                        var result = new EntityImportResult
                        {
                            EntityLogicalName = entityName,
                            TierNumber = tier.TierNumber
                        };
                        try
                        {
                            var groups = context.Lookups!.OrderedGroups(entityName, records);
                            // New records with empty columns are sent as creates, after the others of their level.
                            IReadOnlySet<Entity> newRecords = new HashSet<Entity>();
                            if (effectiveMode == ImportMode.Upsert)
                            {
                                try
                                {
                                    newRecords = await EmptyOnCreate.FindNewAsync(entityName, records, entityFieldMetadata, context,
                                        _connectionPool, _logger, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    // Nothing was sent: the table is reported with those that were never started.
                                    reached.TryRemove(entityName, out _);
                                    throw;
                                }
                            }
                            if (newRecords.Count > 0)
                            {
                                groups = (groups ?? [records])
                                    .SelectMany(level => level.GroupBy(newRecords.Contains).OrderBy(part => part.Key))
                                    .Select(part => (IReadOnlyList<Entity>)part.ToArray()).ToArray();
                            }
                            if (groups == null)
                            {
                                await ImportEntityAsync(result, records, deferredFields, entityFieldMetadata, context,
                                    effectiveMode, warnings, teamReferences, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                // Each level is confirmed before the records that need it are prepared.
                                // Keep a single table result and report errors against the original input order.
                                var rowsAfter = records.Count;
                                var positions = new Dictionary<Guid, int>();
                                for (var index = 0; index < records.Count; index++)
                                    positions.TryAdd(records[index].Id, index);
                                void RestorePosition(MigrationError error)
                                {
                                    if (error.RecordId is Guid id && positions.TryGetValue(id, out var index))
                                        error.RecordIndex = index;
                                }
                                for (var level = 0; level < groups.Count; level++)
                                {
                                    rowsAfter -= groups[level].Count;
                                    var part = new EntityImportResult { EntityLogicalName = entityName, TierNumber = tier.TierNumber };
                                    var returned = false;
                                    try
                                    {
                                        await ImportEntityAsync(part, groups[level], deferredFields, entityFieldMetadata, context,
                                            effectiveMode, warnings, teamReferences, ct, level > 0, rowsAfter,
                                            allNew: newRecords.Contains(groups[level][0])).ConfigureAwait(false);
                                        returned = true;
                                    }
                                    catch (ImportFailureException failure)
                                    {
                                        RestorePosition(failure.Error);
                                        throw;
                                    }
                                    finally
                                    {
                                        foreach (var error in part.Errors.Concat(part.RejectedBeforeWrite))
                                            RestorePosition(error);
                                        AccumulateGroup(result, part);
                                        if (!returned)
                                        {
                                            result.PlannedWrites += rowsAfter;
                                            result.NotAttemptedCount += rowsAfter;
                                        }
                                    }

                                    // One table is one write: without ContinueOnError its first failure ends it.
                                    // Nor is a further level prepared once another table has stopped the import.
                                    if ((!context.Options.ContinueOnError || context.WritesStopped) && rowsAfter > 0 &&
                                        part.FailureCount + part.UnconfirmedCount + part.NotAttemptedCount > 0)
                                    {
                                        result.PlannedWrites += rowsAfter;
                                        result.NotAttemptedCount += rowsAfter;
                                        foreach (var row in groups.Skip(level + 1).SelectMany(rows => rows))
                                            context.WrittenRecords!.MarkUnconfirmed(entityName, row.Id);
                                        break;
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Success = false;
                            // Without a sign-in no table can be written, whatever ContinueOnError says.
                            var signInLost = SingleWrite.IsStop((ex as DataverseConnectionException)?.InnerException ?? ex);
                            var held = signInLost || (!context.Options.ContinueOnError && ex is ImportFailureException);
                            if (held) context.StopWrites();
                            if (ex is ImportFailureException failure)
                            {
                                if (failure.Error.IsRecordFailure) result.FailureCount++;
                                result.NotAttemptedCount = Math.Max(0, result.PlannedWrites - result.RecordCount);
                                result.Errors = result.Errors.Where(e => !e.CleanupDiagnostic)
                                    .Append(failure.Error).Concat(result.Errors.Where(e => e.CleanupDiagnostic)).ToArray();
                            }
                            // The rows left were not sent or were turned away. The others are counted.
                            else if (signInLost)
                            {
                                result.NotAttemptedCount = Math.Max(0, result.PlannedWrites - result.RecordCount);
                            }
                            if (result.RecordCount > 0 || result.NotAttemptedCount > 0 || result.Errors.Count > 0 || result.RejectedBeforeWrite.Count > 0)
                            {
                                result.Duration = entityStopwatch.Elapsed;
                                PublishResult(result);
                            }
                            // Thrown once the tables beside this one have finished the requests they have sent and counted the rest.
                            if (held)
                            {
                                Interlocked.CompareExchange(ref stop, ExceptionDispatchInfo.Capture(ex), null);
                                return;
                            }
                            throw;
                        }

                        // The stop came before the first row of this table was sent.
                        if (context.WritesStopped && result.NotAttemptedCount > 0 && result.RecordCount == 0 && result.RejectedBeforeWrite.Count == 0)
                        {
                            notStarted.Add(entityName);
                            foreach (var row in records.Where(row => !context.WrittenRecords!.IsFiltered(entityName, row.Id)))
                                context.WrittenRecords!.MarkNotStarted(entityName, row.Id);
                        }

                        // Before the result is published: a slow error callback must not leave the other tables writing.
                        if (!context.Options.ContinueOnError &&
                            (!result.Success || result.FailureCount + result.UnconfirmedCount + result.NotAttemptedCount > 0))
                        {
                            context.StopWrites();
                        }

                        result.Duration = entityStopwatch.Elapsed;
                        PublishResult(result);

                        Interlocked.Add(ref tierRecordsSuccess, result.SuccessCount);
                        Interlocked.Add(ref tierRecordsFailed, result.FailureCount);
                        Interlocked.Add(ref tierRecordsNotAttempted, result.NotAttemptedCount);
                        Interlocked.Add(ref tierUnconfirmed, result.UnconfirmedCount);

                        Interlocked.Add(ref overallProcessed, result.RecordCount);

                        if (result.UnconfirmedCount > 0)
                        {
                            var message = $"{entityName}: {result.UnconfirmedCount:N0} write(s) unconfirmed. Verify the target before retrying.";
                            context.OutputManager?.LogProgress(message);
                            context.TrackedProgress.Report(new ProgressEventArgs
                            {
                                Phase = MigrationPhase.Importing, Entity = entityName, Message = message
                            });
                        }

                        if (result.Duration.TotalSeconds > 0)
                        {
                            var rps = result.SuccessCount / result.Duration.TotalSeconds;
                            context.OutputManager?.LogEntityProgress(entityName, result.SuccessCount, records.Count, rps);
                        }

                        if (result.FailureCount > 0)
                        {
                            var errorSummary = result.Errors.FirstOrDefault()?.Message ?? "no error text was returned";
                            context.OutputManager?.LogEntityError(entityName, result.FailureCount, errorSummary);
                        }
                    }).ConfigureAwait(false);
                stop?.Throw();

                // All workers finished. A failure writing the tier summary cannot undo this tier.
                tierCompleted();
                tierStopwatch.Stop();
                var tierDuration = tierStopwatch.Elapsed;
                var tierRps = tierDuration.TotalSeconds > 0
                    ? tierRecordsSuccess / tierDuration.TotalSeconds
                    : 0;

                var tierProblems = string.Join(", ", new[]
                {
                    tierRecordsFailed > 0 ? $"{tierRecordsFailed:N0} failed" : null,
                    tierRecordsNotAttempted > 0 ? $"{tierRecordsNotAttempted:N0} not attempted" : null,
                    tierUnconfirmed > 0 ? $"{tierUnconfirmed:N0} unconfirmed" : null
                }.Where(p => p != null));
                var tierSummaryMessage = tierProblems.Length > 0
                    ? $"Tier {tier.TierNumber} completed: {tier.Entities.Count} entities, {tierRecordsSuccess:N0} records ({tierProblems}) in {tierDuration:mm\\:ss} @ {tierRps:F0} rec/s"
                    : $"Tier {tier.TierNumber} completed: {tier.Entities.Count} entities, {tierRecordsSuccess:N0} records in {tierDuration:mm\\:ss} @ {tierRps:F0} rec/s";

                context.Progress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Importing,
                    TierNumber = tier.TierNumber,
                    TotalTiers = context.Plan.TierCount,
                    Message = tierSummaryMessage
                });

                context.OutputManager?.LogProgress(tierSummaryMessage);

                _logger?.LogInformation("Tier {Tier} complete: {Entities} entities, {Records} records in {Duration}",
                    tier.TierNumber, tier.Entities.Count, tierRecordsSuccess, tierDuration);
            }

            ReportTablesNotStarted(NotStartedTables(), entityResults, context, warnings);
        }

        private bool SkippedByFilter(string entityName, Entity source, ImportContext context)
        {
            // A filter gets its own copy, so it cannot change the caller's record.
            var record = new Entity(source.LogicalName, source.Id);
            record.Attributes.AddRange(source.Attributes);
            return _recordFilters.Any(filter => filter.CanHandle(entityName) && filter.ShouldSkip(record, context));
        }

        private static void ReportTablesNotStarted(
            string[] tables, ConcurrentBag<EntityImportResult> entityResults, ImportContext context, IWarningCollector warnings)
        {
            if (tables.Length == 0) return;

            var causes = entityResults.Where(r => r.FailureCount + r.UnconfirmedCount > 0 || r.OutcomeUncertain)
                .Select(r => r.EntityLogicalName).Distinct().OrderBy(name => name, StringComparer.Ordinal);
            var message = $"Stopped at the first table with a rejected or unconfirmed row ({string.Join(", ", causes)}). " +
                $"These tables were not written: {string.Join(", ", tables)}.";
            warnings.AddWarning(new ImportWarning { Code = ImportWarningCodes.TablesNotStarted, Message = message });
            context.OutputManager?.LogProgress(message);
            context.TrackedProgress.Report(new ProgressEventArgs { Phase = MigrationPhase.Importing, Message = message });
        }

        /// <summary>
        /// Says what an import that failed while writing tables left undone: the later steps of the rows it wrote, and the
        /// tables it did not reach. The failure itself is reported next, and nothing here may replace it.
        /// </summary>
        private static void ReportStopDuringWrites(
            string[] tables, ConcurrentBag<EntityImportResult> entityResults, ImportContext context, IWarningCollector warnings,
            bool cancelled)
        {
            var next = cancelled ? "To finish, " : "Correct the error, then ";
            var written = entityResults.Sum(r => (long)r.SuccessCount);
            var unconfirmed = entityResults.Sum(r => (long)r.UnconfirmedCount);
            var notWritten = tables.Length == 0 ? "" : $" These tables were not written: {string.Join(", ", tables)}.";
            if (tables.Length > 0)
                warnings.AddWarning(new ImportWarning
                {
                    Code = ImportWarningCodes.TablesNotStarted,
                    Message = $"The import {(cancelled ? "was cancelled" : "failed")} before it reached every table." + notWritten
                });

            string message;
            if (written + unconfirmed > 0)
            {
                var rows = unconfirmed == 0 ? $"{written:N0} record(s) written"
                    : $"{written:N0} record(s) written and the {unconfirmed:N0} with an unknown outcome";
                // A second Create of a row that exists is rejected, so the rows already written need Upsert.
                var mode = context.Options.Mode == ImportMode.Create ? " in Upsert mode" : "";
                message = "The import stopped before any deferred lookup, file upload, state or status change, duplicate rule " +
                    $"publication or many-to-many association was applied to the {rows}.{notWritten} " +
                    $"{next}import all of the data again{mode}.";
                warnings.AddWarning(new ImportWarning { Code = ImportWarningCodes.LaterPhasesSkipped, Message = message });
            }
            else if (tables.Length > 0)
            {
                message = $"The import {(cancelled ? "was cancelled" : "failed")} before it reached every table.{notWritten} {next}import again.";
            }
            else
            {
                return;
            }

            TryNotify(() => context.OutputManager?.LogProgress(message));
            TryNotify(() => context.TrackedProgress.Report(
                new ProgressEventArgs { Phase = MigrationPhase.Importing, Message = $"Warning: {message}" }));
        }

        private void AddHandlerWork(Queue<(IPostImportHandler Handler, string Table)> work, MigrationData data)
        {
            foreach (var handler in _postImportHandlers)
            {
                foreach (var table in data.Schema.Entities)
                {
                    if (handler.CanHandle(table.LogicalName))
                        work.Enqueue((handler, table.LogicalName));
                }
            }
        }

        // The steps that run after all records are written, in order.
        private enum LaterStep { None, DeferredLookups, Files, StatusReasons, StateChanges, PostImportHandlers, Associations }

        /// <summary>
        /// Says what an import that stopped after writing its records left undone, in the step it stopped in and in the
        /// later ones. The failure itself is reported next, and nothing here may replace it.
        /// </summary>
        private static void ReportStepsNotDone(
            LaterStep stoppedAt, ImportContext context, IWarningCollector warnings,
            IEnumerable<(IPostImportHandler Handler, string Table)> handlerWork, bool cancelled = false)
        {
            var left = new List<string>();
            var unanswered = new List<string>();
            void Add(int count, string what, int notConfirmed = 0)
            {
                if (count > 0)
                    left.Add($"{count:N0} {what}");
                if (notConfirmed > 0)
                    unanswered.Add($"{notConfirmed:N0} {what}");
            }

            // The work of the records that were written, less what the step has already started.
            void AddStep(int items, StepTally tally, string what) => Add(items - tally.Started, what, tally.NotConfirmed);

            var data = context.Data;
            if (stoppedAt == LaterStep.DeferredLookups)
            {
                if (context.DeferredOutcomes is { Planned: not null } deferred)
                    Add(deferred.Snapshot().NotAttemptedCount, "deferred lookup update(s)", deferred.Snapshot().UnconfirmedCount);
                else if (context.Plan.DeferredFieldCount > 0)
                    left.Add("all deferred lookup updates"); // the phase stopped before it counted them
            }
            if (stoppedAt <= LaterStep.Files)
                AddStep(data.FileData.Sum(table => table.Value.Count(file => context.TryGetWrittenId(table.Key, file.RecordId, out _))),
                    context.FileUploads, "file upload(s)");
            if (stoppedAt <= LaterStep.StatusReasons)
                AddStep(context.ActiveStatusReasons.Sum(table => table.Value.Keys.Count(id => context.TryGetWrittenId(table.Key, id, out _))),
                    context.StatusReasons, "status reason(s) of active records");
            if (stoppedAt <= LaterStep.StateChanges)
                AddStep(context.StateTransitions.GetEntityNames().Sum(table => context.StateTransitions.GetTransitions(table)
                    .Count(change => context.TryGetWrittenId(table, change.RecordId, out _))), context.StateChanges, "state or status change(s)");
            AddStep(handlerWork.Select(work => work.Table).Distinct().Sum(table => context.IdMappings.GetMappingsForEntity(table)?.Keys
                .Except(DuplicateRuleHandler.UnpublishedInFile(table, context))
                .Count(id => context.TryGetWrittenId(table, id, out _)) ?? 0), context.Publications, "duplicate rule publication(s)");
            AddStep(data.RelationshipData.Sum(table => table.Value
                .Where(link => context.TryGetWrittenId(table.Key, link.SourceId, out _))
                .Sum(link => link.TargetIds.Count)), context.Links, "many-to-many association(s)");
            if (left.Count + unanswered.Count == 0)
                return;

            // A second Create of a row that exists is rejected, so the rows already written need Upsert.
            var mode = context.Options.Mode == ImportMode.Create ? " in Upsert mode" : "";
            var message = "The import stopped after the records were written. " +
                (left.Count > 0 ? $"Not attempted: {string.Join(", ", left)}. " : "") +
                (unanswered.Count > 0 ? $"Sent, but not confirmed: {string.Join(", ", unanswered)}. " : "") +
                $"{(cancelled ? "To finish, " : "Correct the error, then ")}import all of the data again{mode}.";
            warnings.AddWarning(new ImportWarning { Code = ImportWarningCodes.LaterPhasesSkipped, Message = message });
            TryNotify(() => context.OutputManager?.LogProgress(message));
            TryNotify(() => context.TrackedProgress.Report(
                new ProgressEventArgs { Phase = MigrationPhase.Importing, Message = $"Warning: {message}" }));
        }

        /// <summary>
        /// Counts the source records of tables marked <c>importMode="skip"</c>, which the
        /// entity phase never writes.
        /// </summary>
        private static int CountSkipTableRecords(MigrationData data)
        {
            var count = 0;
            foreach (var entity in data.Schema.Entities)
            {
                if (entity.ImportMode == ImportMode.Skip
                    && data.EntityData.TryGetValue(entity.LogicalName, out var records))
                {
                    count += records.Count;
                }
            }

            return count;
        }

        // Statistics are optional. Sampling them must not replace a settled import result.
        private PoolStatistics? TryGetPoolStatistics()
        {
            try { return _connectionPool.Statistics; }
            catch (Exception) { return null; }
        }

        // A secondary notification must not interrupt cleanup or replace an import or report error.
        // ErrorCallback itself still propagates to the SDK caller.
        private static void TryNotify(Action notify)
        {
            try { notify(); }
            catch (Exception) { /* Preserve the primary outcome. */ }
        }

        /// <summary>
        /// Builds the successful import result.
        /// </summary>
        private ImportResult BuildImportResult(
            int tiersProcessed,
            ConcurrentBag<EntityImportResult> entityResults,
            ConcurrentQueue<MigrationError> errors,
            IWarningCollector warnings,
            int totalImported,
            int sourceRecordCount,
            int skippedRecordCount,
            PhaseResult deferredResult,
            PhaseResult stateTransitionResult,
            PhaseResult relationshipResult,
            int otherFailures,
            MigrationData data,
            TimeSpan duration,
            TimeSpan phase1Duration,
            TimeSpan phase2Duration,
            TimeSpan phase3Duration,
            ImportOptions options,
            IProgressReporter progress)
        {
            var unexpectedSkips = warnings.GetWarnings().Count(w => w.Code is ImportWarningCodes.ReferencesNotSent or ImportWarningCodes.RoleMappingSkipped);
            var skippedLinks = unexpectedSkips + warnings.GetWarnings().Count(w => w.Code == ImportWarningCodes.SourceSkipped);
            var recordsNotAttempted = entityResults.Sum(r => r.NotAttemptedCount);
            var deferredNotAttempted = deferredResult.NotAttemptedCount;
            // Both streams are checked. A report write failure that did not stop the import (for example,
            // one a caller's own code caught) still means the report is incomplete: the import is not
            // reported as a success.
            var reportIncomplete = options.OutputManager?.HasStreamFailure == true;
            if (reportIncomplete && !warnings.GetWarnings().Any(w => w.Code == "REPORT_INCOMPLETE"))
            {
                warnings.AddWarning(new ImportWarning
                {
                    Code = "REPORT_INCOMPLETE",
                    Message = ImportOutputManager.IncompleteMessage
                });
            }

            var recordsIncomplete = FailedRecordCount.Of(errors).Incomplete;
            var result = new ImportResult
            {
                RecordsIncomplete = recordsIncomplete,
                Success = errors.IsEmpty && !reportIncomplete && unexpectedSkips == 0 && relationshipResult.FailureCount == 0
                    && deferredResult.FailureCount == 0 && entityResults.All(r => r.Success)
                    && recordsNotAttempted == 0 && deferredNotAttempted == 0 && deferredResult.UnconfirmedCount == 0,
                TiersProcessed = tiersProcessed,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = totalImported,
                RecordsUpdated = deferredResult.SuccessCount,
                RecordsNotAttempted = recordsNotAttempted,
                RecordsUnconfirmed = entityResults.Sum(r => r.UnconfirmedCount),
                DeferredUpdatesUnconfirmed = deferredResult.UnconfirmedCount,
                DeferredUpdatesNotAttempted = deferredNotAttempted,
                RelationshipsProcessed = relationshipResult.SuccessCount,
                RelationshipsFailed = relationshipResult.FailureCount,
                RelationshipsSkipped = skippedLinks,
                UnresolvedLookupFailures = deferredResult.UnresolvedCount,
                UnresolvedLookupsSkipped = CountUnresolvedLookupsSkipped(warnings),
                Duration = duration,
                Phase1Duration = phase1Duration,
                Phase2Duration = phase2Duration,
                Phase3Duration = phase3Duration,
                EntityResults = entityResults.ToArray(),
                Errors = errors.ToArray(),
                PoolStatistics = TryGetPoolStatistics(),
                Warnings = warnings.GetWarnings()
            };

            // Aggregate entity result stats in a single pass for efficiency
            var recordFailureCount = 0;
            var createdAgg = 0;
            var updatedAgg = 0;
            var hasCreated = false;
            var hasUpdated = false;

            foreach (var r in entityResults)
            {
                recordFailureCount += r.FailureCount;
                if (r.CreatedCount.HasValue)
                {
                    hasCreated = true;
                    createdAgg += r.CreatedCount.Value;
                }
                if (r.UpdatedCount.HasValue)
                {
                    hasUpdated = true;
                    updatedAgg += r.UpdatedCount.Value;
                }
            }

            // Do not present a known subset as the complete create/update split.
            var incompleteSplit = entityResults.Any(r => r.SuccessCount > 0 &&
                (r.CreatedCount == null || r.UpdatedCount == null));
            var totalCreated = hasCreated && !incompleteSplit ? (int?)createdAgg : null;
            var totalUpdated = hasUpdated && !incompleteSplit ? (int?)updatedAgg : null;
            var totalFailureCount = recordFailureCount + deferredResult.FailureCount + stateTransitionResult.FailureCount + otherFailures;
            string[] TableNames(Func<EntitySchema, bool> include) =>
                data.Schema.Entities.Where(include).Select(table => table.LogicalName).ToArray();

            progress.Complete(new MigrationResult
            {
                Success = result.Success,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = result.RecordsImported,
                RecordsProcessed = result.RecordsImported + result.RecordsUpdated + totalFailureCount
                    + result.RecordsUnconfirmed + result.DeferredUpdatesUnconfirmed,
                SuccessCount = result.RecordsImported + result.RecordsUpdated,
                FailureCount = totalFailureCount,
                NotAttemptedCount = recordsNotAttempted > 0 ? recordsNotAttempted : null,
                DeferredUpdatesNotAttempted = deferredNotAttempted > 0 ? deferredNotAttempted : null,
                CreatedCount = totalCreated,
                UpdatedCount = totalUpdated,
                RelationshipsSkipped = skippedLinks > 0 ? skippedLinks : null,
                FilteredRecordCount = entityResults.Sum(r => r.TableSkipped ? 0 : r.SkippedCount),
                EntityFailureCount = recordFailureCount,
                RecordsIncomplete = recordsIncomplete > 0 ? recordsIncomplete : null,
                SkippedTables = TableNames(table => table.ImportMode == ImportMode.Skip),
                EmptyTables = TableNames(table => table.ImportMode != ImportMode.Skip &&
                    data.EntityData.TryGetValue(table.LogicalName, out var rows) && rows.Count == 0),
                M2MCount = relationshipResult.SuccessCount > 0 ? relationshipResult.SuccessCount : null,
                RelationshipsFailed = relationshipResult.FailureCount > 0 ? relationshipResult.FailureCount : null,
                UnresolvedLookupFailures = result.UnresolvedLookupFailures > 0 ? result.UnresolvedLookupFailures : null,
                UnresolvedLookupsSkipped = result.UnresolvedLookupsSkipped > 0 ? result.UnresolvedLookupsSkipped : null,
                SkippedRecordCount = skippedRecordCount > 0 ? skippedRecordCount : null,
                RecordsUnconfirmed = result.RecordsUnconfirmed > 0 ? result.RecordsUnconfirmed : null,
                DeferredUpdatesUnconfirmed = result.DeferredUpdatesUnconfirmed > 0 ? result.DeferredUpdatesUnconfirmed : null,
                PoolStatistics = result.PoolStatistics,
                Duration = result.Duration,
                Errors = errors.ToArray()
            });

            // Complete is the last notification. The observer can break this import's own report there and
            // swallow the failure, after Complete has already seen Success = true. The returned result is
            // authoritative: it fails with one REPORT_INCOMPLETE. Complete is not called again, no error row
            // is added and the counts are unchanged.
            MarkReportIncomplete(result, warnings, options);
            return result;
        }

        /// <summary>
        /// When this import's own report manager (<see cref="ImportOptions.OutputManager"/>, either stream)
        /// has failed, marks <paramref name="result"/> failed and adds one REPORT_INCOMPLETE warning.
        /// Idempotent; never adds an error row or changes a count. Another manager's failure or an unrelated
        /// exception is not seen here.
        /// </summary>
        private static void MarkReportIncomplete(ImportResult result, IWarningCollector warnings, ImportOptions options)
        {
            if (options.OutputManager?.HasStreamFailure != true)
                return;

            result.Success = false;
            if (result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE"))
                return;

            if (!warnings.GetWarnings().Any(w => w.Code == "REPORT_INCOMPLETE"))
            {
                warnings.AddWarning(new ImportWarning
                {
                    Code = "REPORT_INCOMPLETE",
                    Message = ImportOutputManager.IncompleteMessage
                });
            }
            result.Warnings = warnings.GetWarnings();
        }

        /// <summary>
        /// Builds the failure import result when an exception occurs.
        /// </summary>
        private ImportResult BuildFailureResult(
            int completedTiers,
            bool stoppedDuringWrites,
            ConcurrentBag<EntityImportResult> entityResults,
            ConcurrentQueue<MigrationError> errors,
            IWarningCollector warnings,
            int sourceRecordCount,
            TimeSpan duration,
            PhaseResult? deferredResult,
            PhaseResult? relationshipResult,
            Exception ex,
            bool streamFailed,
            ImportOptions options,
            IProgressReporter progress,
            bool observerFailed = false,
            bool cleanupDiagnostic = false,
            IReadOnlyList<MigrationError>? rejections = null,
            MigrationError? rejection = null)
        {
            // rejections: errors already in errors that say what stopped the import and that the callback has not seen.
            // rejection: the one to show as the failure.
            var safeMessage = ConnectionStringRedactor.RedactExceptionMessage(ex.Message);

            var exceptionError = (ex as ImportFailureException)?.Error ?? new MigrationError
            {
                Phase = MigrationPhase.Importing,
                Message = safeMessage,
                // Classify the stop explicitly: its message names the steps it skipped, and text matching
                // would read "duplicate rule publication" as a duplicate record.
                Pattern = ex is UnresolvedLookupException ? UnresolvedLookupException.ErrorPattern : null,
                // A strict stop on a client release failure after a confirmed deferred update (#2218): the row
                // is kept and reported, but no record failed, so report summaries do not count it as one.
                CleanupDiagnostic = cleanupDiagnostic
            };

            var result = new ImportResult
            {
                RecordsIncomplete = FailedRecordCount.Of(errors).Incomplete,
                Success = false,
                TiersProcessed = completedTiers,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = entityResults.Sum(r => r.SuccessCount),
                RecordsNotAttempted = entityResults.Sum(r => r.NotAttemptedCount),
                RecordsUnconfirmed = entityResults.Sum(r => r.UnconfirmedCount),
                DeferredUpdatesNotAttempted = deferredResult?.NotAttemptedCount ?? 0,
                DeferredUpdatesUnconfirmed = deferredResult?.UnconfirmedCount ?? 0,
                StoppedWriteFailureCount = stoppedDuringWrites ? entityResults.Sum(r => r.FailureCount) : null,
                RecordsUpdated = deferredResult?.SuccessCount ?? 0,
                RelationshipsProcessed = relationshipResult?.SuccessCount ?? 0,
                RelationshipsFailed = relationshipResult?.FailureCount ?? 0,
                RelationshipsSkipped = warnings.GetWarnings().Count(w => w.Code is ImportWarningCodes.ReferencesNotSent or ImportWarningCodes.RoleMappingSkipped or ImportWarningCodes.SourceSkipped),
                UnresolvedLookupFailures = ex is UnresolvedLookupException unresolved
                    ? unresolved.Errors.Count : deferredResult?.UnresolvedCount ?? 0,
                UnresolvedLookupsSkipped = CountUnresolvedLookupsSkipped(warnings),
                Duration = duration,
                EntityResults = entityResults.ToArray(),
                // An observer or error callback failing after a file rejection is not a record failure:
                // the file errors are already in errors and were already reported.
                Errors = streamFailed || observerFailed || rejections != null || ex is OperationCanceledException or ImportFailureException
                    ? errors.ToArray() : errors.Append(exceptionError).ToArray(),
                PoolStatistics = TryGetPoolStatistics(),
                Warnings = warnings.GetWarnings()
            };

            // This import's report health is checked after every notification and before every return, so a
            // failure an observer or callback swallowed is still reported, once.
            MarkReportIncomplete(result, warnings, options);
            if (ex is OperationCanceledException)
                return result;

            // Keep the import failure separate from any failure delivering the report.
            // A throwing ErrorCallback still propagates to the SDK caller.
            // Preserve the original cleanup/observer exception and the primary row's uncertainty count.
            var immediateStop = ex is ImportFailureException && exceptionError.Pattern == UnresolvedLookupException.ErrorPattern;
            var reported = ex is ImportFailureException || (stoppedDuringWrites && result.RecordsUnconfirmed > 0)
                ? new ImportFailureException(exceptionError, result.Errors.Count(e => e.IsUnconfirmed),
                    immediateStop ? result.StoppedWriteFailureCount : null, immediateStop ? result.RecordsNotAttempted : null,
                    cause: ex is ImportFailureException ? ex.InnerException : ex)
                : rejection != null
                    ? new ImportFailureException(rejection, result.Errors.Count(e => e.IsUnconfirmed),
                        message: $"{rejection.EntityLogicalName} {rejection.RecordId}: {rejection.Message}", cause: ex)
                    : ex;
            TryNotify(() => progress.Error(reported, "Import failed"));
            // The reporter can break a report stream while being told of the failure.
            MarkReportIncomplete(result, warnings, options);
            if (streamFailed || observerFailed || ex is ImportFailureException)
                return result;

            try
            {
                if (options.ErrorCallback is { } reportError)
                {
                    if (ex is UnresolvedLookupException stop)
                    {
                        foreach (var error in stop.Errors)
                            reportError(error);
                    }
                    if (rejections == null)
                        reportError(exceptionError);
                    else
                        foreach (var error in rejections)
                            reportError(error);
                }
            }
            catch
            {
                // A strict stop can encounter its first stream failure while reporting the stop.
                MarkReportIncomplete(result, warnings, options);
                TryNotify(() => (progress as IProgress<ImportResult>)?.Report(result));
                throw;
            }

            // The callback can break this import's report and swallow the failure. The row stays as it is.
            MarkReportIncomplete(result, warnings, options);
            return result;
        }

        private static int CountUnresolvedLookupsSkipped(IWarningCollector warnings)
        {
            return warnings.GetWarnings().Count(w => w.Code == ImportWarningCodes.UnresolvedLookupSkipped);
        }

        private static void AccumulateGroup(EntityImportResult total, EntityImportResult part)
        {
            if (part.RecordCount != 0)
            {
                total.CreatedCount = (total.RecordCount == 0 ? 0 : total.CreatedCount) + part.CreatedCount;
                total.UpdatedCount = (total.RecordCount == 0 ? 0 : total.UpdatedCount) + part.UpdatedCount;
            }
            total.PlannedWrites += part.PlannedWrites;
            total.RecordCount += part.RecordCount;
            total.SkippedCount += part.SkippedCount;
            total.SuccessCount += part.SuccessCount;
            total.FailureCount += part.FailureCount;
            total.NotAttemptedCount += part.NotAttemptedCount;
            total.UnansweredCount += part.UnansweredCount;
            total.LaterPhasesSkipped |= part.LaterPhasesSkipped;
            total.OutcomeUncertain |= part.OutcomeUncertain;
            total.Success &= part.Success;
            total.RejectedBeforeWrite.AddRange(part.RejectedBeforeWrite);
            if (part.Errors.Count > 0) total.Errors = total.Errors.Concat(part.Errors).ToArray();
        }

        private async Task ImportEntityAsync(
            EntityImportResult result,
            IReadOnlyList<Entity> records,
            IReadOnlyList<string>? deferredFields,
            IReadOnlyDictionary<string, FieldValidity> fieldMetadata,
            ImportContext context,
            ImportMode effectiveMode,
            IWarningCollector warnings,
            ConcurrentBag<TeamReferenceTally> teamReferences,
            CancellationToken cancellationToken,
            bool earlierRowsSent = false,
            int rowsAfter = 0,
            bool allNew = false)
        {
            var entityName = result.EntityLogicalName;
            var tierNumber = result.TierNumber;
            var deferredSet = deferredFields != null
                ? new HashSet<string>(deferredFields, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var options = context.Options;
            var idMappings = context.IdMappings;
            var progress = context.Progress;

            _logger?.LogDebug("Importing {Count} records for {Entity}", records.Count, entityName);

            // Look up field schemas for date mode
            var entitySchema = context.Data.Schema.Entities
                .FirstOrDefault(e => e.LogicalName.Equals(entityName, StringComparison.OrdinalIgnoreCase));
            var dateFieldModes = new Dictionary<string, DateMode>(StringComparer.OrdinalIgnoreCase);
            if (entitySchema != null)
            {
                foreach (var field in entitySchema.Fields)
                {
                    if (field.DateMode != DateMode.Absolute)
                    {
                        dateFieldModes[field.LogicalName] = field.DateMode;
                    }
                }
            }

            // Prepare records: apply handlers, remap lookups, null deferred fields, filter
            var preparedRecords = new List<Entity>();
            List<Guid?>? ownerMappingList = options.ImpersonateOwners ? new List<Guid?>() : null;
            var teamsNotImported = new TeamReferenceTally(entityName, tierNumber);
            var pendingStates = new List<(Guid Id, StateTransitionData Transition)>();
            var activeReasons = new List<(Guid Id, int Reason)>();
            var statesNotSet = new HashSet<Guid>();
            foreach (var source in records)
            {
                // Keep the caller's payload intact for verification and resume.
                var record = new Entity(source.LogicalName, source.Id);
                record.Attributes.AddRange(source.Attributes);
                // Step 1: Apply record filters
                var shouldSkip = false;
                foreach (var filter in _recordFilters)
                {
                    if (filter.CanHandle(entityName) && filter.ShouldSkip(record, context))
                    {
                        shouldSkip = true;
                        break;
                    }
                }
                if (shouldSkip)
                {
                    context.WrittenRecords!.MarkFiltered(entityName, source.Id);
                    result.SkippedCount++;
                    continue;
                }

                // Step 2: Collect state transitions (before stripping statecode/statuscode)
                // Use first matching handler only — each entity has at most one handler by design.
                var statesBefore = pendingStates.Count;
                var stateHandler = _stateTransitionHandlers.FirstOrDefault(h => h.CanHandle(entityName));
                if (stateHandler != null)
                {
                    var transition = stateHandler.GetTransition(record, context);
                    if (transition != null)
                    {
                        pendingStates.Add((record.Id, transition));
                    }
                    else if (stateHandler is IUnsetStateHandler unset && unset.IsStateNotSet(record))
                    {
                        statesNotSet.Add(record.Id);
                    }
                }

                // Step 2b: Generic state transition collection for entities without handlers
                if (stateHandler == null)
                {
                    var sc = record.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0;
                    var stc = record.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1;
                    if (sc != 0)
                    {
                        pendingStates.Add((record.Id, new StateTransitionData
                        {
                            EntityName = entityName,
                            RecordId = record.Id,
                            StateCode = sc,
                            StatusCode = stc
                        }));
                    }
                }

                // Step 2c: The status reason of an active record is set after the write, when the target's state is known.
                // A duplicate detection rule is left out: its state 0 is "unpublished", and publishing sets its reason.
                if (pendingStates.Count == statesBefore
                    && record.GetAttributeValue<OptionSetValue>("statecode")?.Value == 0
                    && record.GetAttributeValue<OptionSetValue>("statuscode") is { } reason
                    && !entityName.Equals("duplicaterule", StringComparison.OrdinalIgnoreCase)
                    && TargetHas(fieldMetadata, "statecode") && TargetHas(fieldMetadata, "statuscode"))
                {
                    activeReasons.Add((record.Id, reason.Value));
                }

                // Step 3: Strip statecode and statuscode from ALL records (AC-05)
                record.Attributes.Remove("statecode");
                record.Attributes.Remove("statuscode");

                // Step 4: Apply record transformers
                var transformed = record;
                foreach (var transformer in _recordTransformers)
                {
                    if (transformer.CanHandle(entityName))
                    {
                        transformed = transformer.Transform(transformed, context);
                    }
                }

                // Step 5: Apply date shifting for non-absolute DateMode fields
                if (context.DateShift != TimeSpan.Zero && dateFieldModes.Count > 0)
                {
                    foreach (var (fieldName, mode) in dateFieldModes)
                    {
                        if (transformed.Contains(fieldName) && transformed[fieldName] is DateTime dtValue)
                        {
                            var shifted = DateShifter.Shift(dtValue, mode, context.DateShift);
                            if (shifted.HasValue)
                            {
                                transformed[fieldName] = shifted.Value;
                            }
                        }
                    }
                }

                // Extract owner mapping BEFORE PrepareRecordForImport may strip ownerid
                // Built alongside preparedRecords to keep indices aligned after filtering
                if (ownerMappingList != null)
                {
                    Guid? mappedOwner = null;
                    // Only a user owner is impersonated. A team-owned record is written as the importing
                    // identity, with ownerid still the team: the user mapping (and its default user) is
                    // for users, and impersonating an unrelated user would make that user the creator.
                    if (record.Contains("ownerid") && record["ownerid"] is EntityReference ownerRef
                        && IsSystemUserReference(ownerRef.LogicalName))
                    {
                        if (options.UserMappings!.TryGetMappedUserId(ownerRef.Id, out var mappedId))
                        {
                            mappedOwner = mappedId;
                        }
                    }
                    ownerMappingList.Add(mappedOwner);
                }

                try
                {
                    var teams = new List<(string Field, EntityReference Team)>();
                    var usersLeftOut = new List<string>();
                    var prepared = PrepareRecordForImport(
                        source, transformed, deferredSet, fieldMetadata, context, options, effectiveMode, teams,
                        usersLeftOut, out var ownerLeftOut);
                    if (ownerLeftOut)
                        context.UserFallbacks.AddOwner(entityName, prepared.Id);
                    if (usersLeftOut.Count > 0)
                    {
                        context.UserFallbacks.AddOther(entityName, prepared.Id, usersLeftOut);
                        var required = usersLeftOut.Where(field => context.Lookups!.IsRequired(entityName, field)).ToArray();
                        if (required.Length > 0 && prepared.Id != Guid.Empty)
                            result.RequiredUsersLeftOut[prepared.Id] = required;
                    }
                    if (allNew || effectiveMode == ImportMode.Create)
                    {
                        foreach (var column in EmptyOnCreate.Columns(context, source, fieldMetadata))
                        {
                            if (!prepared.Contains(column)) prepared[column] = null;
                        }
                    }
                    // A row refused above is not sent, so its team references are not counted.
                    foreach (var (field, team) in teams)
                        teamsNotImported.Add(preparedRecords.Count, field, team);
                    preparedRecords.Add(prepared);
                }
                catch (ImportFailureException rejection) when (rejection.Error.Pattern == UnresolvedLookupException.ErrorPattern)
                {
                    context.WrittenRecords!.MarkUnconfirmed(entityName, source.Id);
                    if (!options.ContinueOnError)
                    {
                        var error = rejection.Error;
                        result.PlannedWrites = records.Count - result.SkippedCount - 1;
                        error.Message += $" Import stopped before sending {(earlierRowsSent ? "the remaining" : "any")} {entityName} rows. " +
                            $"1 rejected, {result.PlannedWrites + rowsAfter} not attempted in this table.";
                        throw new ImportFailureException(error);
                    }
                    result.RejectedBeforeWrite.Add(rejection.Error);
                    if (ownerMappingList != null)
                        ownerMappingList.RemoveAt(ownerMappingList.Count - 1);
                }
            }

            // Published before the write, so the references are still reported if the write throws.
            if (!teamsNotImported.IsEmpty)
            {
                teamReferences.Add(teamsNotImported);
            }

            if (preparedRecords.Count == 0)
            {
                return;
            }

            // The records were prepared by the rules of the table's mode. The write must not change one that exists.
            if (allNew) effectiveMode = ImportMode.Create;

            // Convert to array for ExecuteWithOwnerGroupingAsync
            var ownerMapping = ownerMappingList?.ToArray();

            // Create progress adapter that bridges BulkOperationExecutor progress to IProgressReporter
            var progressAdapter = ProgressAdapterFactory.Create(progress, snapshot =>
            {
                // Reported after each batch. The tables beside this one must not wait for its other batches to finish.
                if (!options.ContinueOnError && snapshot.Failed > 0)
                    context.StopWrites();
                return new ProgressEventArgs
                {
                    Phase = MigrationPhase.Importing,
                    Entity = entityName,
                    TierNumber = tierNumber,
                    Current = (int)snapshot.Processed,
                    Total = (int)snapshot.Total,
                    SuccessCount = (int)snapshot.Succeeded,
                    FailureCount = (int)snapshot.Failed,
                    RecordsPerSecond = snapshot.RatePerSecond,
                    EstimatedRemaining = snapshot.EstimatedRemaining
                };
            });

            // Pass ALL records to BulkOperationExecutor - it handles batching dynamically
            var bulkOptions = new BulkOperationOptions
            {
                ContinueOnError = options.ContinueOnError,
                StopRequested = () => context.WritesStopped,
                BypassCustomLogic = options.BypassCustomPlugins,
                BypassPowerAutomateFlows = options.BypassPowerAutomateFlows
            };

            result.PlannedWrites = preparedRecords.Count;
            BulkOperationResult bulkResult;
            if (options.UseBulkApis)
            {
                // Track if we fell back to individual operations (for warning emission)
                var wasKnownBulkNotSupported = _prober.IsKnownBulkNotSupported(entityName);

                var operationType = ToBulkOperationType(effectiveMode);

                if (options.ImpersonateOwners && ownerMapping != null)
                {
                    // Group records by mapped owner for impersonation
                    bulkResult = await ExecuteWithOwnerGroupingAsync(
                        entityName, preparedRecords, ownerMapping, operationType, bulkOptions,
                        effectiveMode, options, result, progressAdapter, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    bulkResult = await _prober.ExecuteWithProbeAsync(
                        entityName,
                        preparedRecords,
                        operationType,
                        bulkOptions,
                        null,
                        async (_, recs) => await ExecuteIndividualOperationsAsync(entityName, recs.ToList(), effectiveMode, options, result, bulkOptions.StopRequested, null, cancellationToken).ConfigureAwait(false),
                        progressAdapter,
                        cancellationToken,
                        partial => PreservePartial(result, effectiveMode, partial)).ConfigureAwait(false);
                }

                // Emit warning if bulk fallback occurred during this call (not previously known)
                if (!wasKnownBulkNotSupported && _prober.IsKnownBulkNotSupported(entityName))
                {
                    warnings.AddWarning(new ImportWarning
                    {
                        Code = ImportWarningCodes.BulkNotSupported,
                        Entity = entityName,
                        Message = "Entity does not support bulk operations, fell back to individual operations",
                        Impact = $"Reduced throughput for {preparedRecords.Count} records"
                    });

                    _logger?.LogInformation("Successfully imported {SuccessCount}/{TotalCount} {Entity} records via individual operations",
                        bulkResult.SuccessCount, preparedRecords.Count, entityName);
                }
            }
            else
            {
                if (options.ImpersonateOwners && ownerMapping != null)
                {
                    bulkResult = await ExecuteWithOwnerGroupingAsync(
                        entityName, preparedRecords, ownerMapping, ToBulkOperationType(effectiveMode), bulkOptions,
                        effectiveMode, options, result, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // UseBulkApis is false - use individual operations directly
                    bulkResult = await ExecuteIndividualOperationsAsync(entityName, preparedRecords, effectiveMode, options, result, bulkOptions.StopRequested, null, cancellationToken).ConfigureAwait(false);
                }
            }

            // A source ID is not a receipt. Only confirmed entity writes can own later effects.
            var written = context.WrittenRecords!;
            var accountedFor = written.MarkWritten(entityName, preparedRecords, bulkResult);
            result.OutcomeUncertain = !accountedFor || bulkResult.Errors.Any(error => error.IsUnconfirmed);
            foreach (var row in preparedRecords)
            {
                if (written.Contains(entityName, row.Id))
                    idMappings.AddMapping(entityName, row.Id, row.Id);
                else if (written.IsUnknown(entityName, row.Id))
                    result.LaterPhasesSkipped = true;
                else if (written.IsFiltered(entityName, row.Id) || written.HasConfirmedOccurrence(entityName, row.Id))
                    result.LaterPhasesSkipped = result.OutcomeUncertain = true;
            }
            foreach (var (id, transition) in pendingStates)
            {
                if (written.Contains(entityName, id))
                    context.StateTransitions.Add(entityName, id, transition);
            }
            if (_stateTransitionHandlers.FirstOrDefault(h => h.CanHandle(entityName)) is IUnsetStateHandler { UnsetStates: var states })
            {
                var ids = preparedRecords.Select(row => row.Id).Distinct().Where(id => written.Contains(entityName, id)).ToList();
                var notSet = ids.Count(statesNotSet.Contains);
                // The rows of a table in a cycle can come in several parts.
                context.StatesNotSet.AddOrUpdate(entityName, (states, notSet, ids.Count),
                    (_, sum) => (states, sum.NotSet + notSet, sum.Written + ids.Count));
            }
            if (effectiveMode is ImportMode.Create or ImportMode.Upsert && entitySchema != null)
            {
                var filled = entitySchema.Fields.Select(field => field.LogicalName)
                    .Where(field => fieldMetadata.TryGetValue(field, out var info) && info.IsValidForCreate && info.HasCreateDefault);
                context.CreateDefaults.Add(entityName, filled, preparedRecords.Where(row => written.Contains(entityName, row.Id)));
            }
            // A record that the file lists twice, and that has a state change too, gets only the state change.
            var changesState = pendingStates.Select(pending => pending.Id).ToHashSet();
            foreach (var (id, reason) in activeReasons)
            {
                if (written.Contains(entityName, id) && !changesState.Contains(id))
                    context.ActiveStatusReasons.GetOrAdd(entityName, _ => new Dictionary<Guid, int>())[id] = reason;
            }
            if (result.LaterPhasesSkipped)
                warnings.AddWarning(new ImportWarning
                {
                    Code = ImportWarningCodes.LaterPhasesSkipped, Entity = entityName,
                    Message = result.OutcomeUncertain
                        ? $"Later writes were withheld for unconfirmed or ambiguous {entityName} records. Verify the target before retrying."
                        : $"Later writes were withheld for {entityName}: some of its rows never ran, and which ones is not known."
                });

            // A short bulk response proves a count, never the identity of the missing row.
            result.UnansweredCount = Math.Max(0, preparedRecords.Count - bulkResult.TotalCount - bulkResult.NotAttemptedCount);
            result.RecordCount = bulkResult.TotalCount + result.UnansweredCount;
            result.NotAttemptedCount = bulkResult.NotAttemptedCount;
            result.SuccessCount = bulkResult.SuccessCount;
            result.FailureCount = ConfirmedFailures(bulkResult);
            result.CreatedCount = effectiveMode == ImportMode.Upsert ? bulkResult.CreatedCount
                : effectiveMode == ImportMode.Create ? result.SuccessCount : 0;
            result.UpdatedCount = effectiveMode == ImportMode.Upsert ? bulkResult.UpdatedCount
                : effectiveMode == ImportMode.Update ? result.SuccessCount : 0;
            if (result.Errors.Count == 0 && bulkResult.Errors.Count > 0)
            {
                result.Errors = WriteErrors(result, effectiveMode, bulkResult.Errors);
            }
            result.Success = !result.LaterPhasesSkipped && bulkResult.FailureCount == 0 && bulkResult.SuccessCount == preparedRecords.Count;
        }

        // A column that the target lacks was reported before the first write. Without metadata, Dataverse decides.
        private static bool TargetHas(IReadOnlyDictionary<string, FieldValidity> fields, string column) =>
            fields.Count == 0 || fields.ContainsKey(column);

        // The shared SDK counts all unsuccessful operations. Only migration separates
        // confirmed row failures from writes that still require target verification.
        private static int ConfirmedFailures(BulkOperationResult result) =>
            result.FailureCount - result.Errors.Count(error => error.IsUnconfirmed);

        private static void PreservePartial(
            EntityImportResult result, ImportMode mode, BulkOperationResult completed, IReadOnlyList<int>? indices = null)
        {
            result.RecordCount += completed.TotalCount;
            result.NotAttemptedCount += completed.NotAttemptedCount;
            result.SuccessCount += completed.SuccessCount;
            result.FailureCount += ConfirmedFailures(completed);
            if (completed.CreatedCount is int created) result.CreatedCount = (result.CreatedCount ?? 0) + created;
            if (completed.UpdatedCount is int updated) result.UpdatedCount = (result.UpdatedCount ?? 0) + updated;

            if (completed.Errors.Count > 0)
            {
                var errors = WriteErrors(result, mode, completed.Errors);
                if (indices != null)
                {
                    foreach (var error in errors)
                    {
                        if (error.RecordIndex is int index && index >= 0 && index < indices.Count)
                        {
                            error.RecordIndex = indices[index];
                        }
                    }
                }
                result.Errors = result.Errors.Concat(errors).ToArray();
            }
        }

        private static List<MigrationError> WriteErrors(
            EntityImportResult result, ImportMode effectiveMode, IReadOnlyList<BulkOperationError> errors)
        {
            var entityName = result.EntityLogicalName;

            // Only the failed request can establish that the named target was in its batch.
            // The prepared input also contains other probes, batches and impersonated groups.
            // Project the shared batch evidence once, before discarding unsupported advice.
            IReadOnlyList<BatchFailureDiagnostic>? lastBatch = null;
            IReadOnlyList<BatchFailureDiagnostic>? evidence = null;
            HashSet<Guid>? confirmedSiblingIds = null;
            var allErrors = new List<MigrationError>(errors.Count);
            foreach (var error in errors)
            {
                if (!ReferenceEquals(lastBatch, error.Diagnostics))
                {
                    lastBatch = error.Diagnostics;
                    evidence = ImportErrorClassifier.ReferenceEvidence(lastBatch);
                    confirmedSiblingIds = lastBatch?
                        .Where(d => d.Pattern == "SAME_BATCH_REFERENCE" &&
                            string.Equals(d.ReferencedEntityName, entityName, StringComparison.OrdinalIgnoreCase))
                        .Select(d => d.ReferencedId)
                        .ToHashSet();
                }

                allErrors.Add(WriteError(result, effectiveMode, error, confirmedSiblingIds, evidence));
            }

            return allErrors;
        }

        private static MigrationError WriteError(
            EntityImportResult result,
            ImportMode mode,
            BulkOperationError error,
            ISet<Guid>? confirmedSiblingIds = null,
            IReadOnlyList<BatchFailureDiagnostic>? diagnostics = null,
            int? inputIndex = null)
        {
            var entityName = result.EntityLogicalName;
            var message = error.Message;
            // Only Dataverse knows whether it needs the value: the record can exist already, and
            // Dataverse can fill a required column itself. It cannot say that the import left the value out.
            if (!error.IsUnconfirmed && error.RecordId is Guid id &&
                result.RequiredUsersLeftOut.TryGetValue(id, out var leftOut))
            {
                message = message.TrimEnd();
                message += (message.Length == 0 || message[^1] is '.' or '!' or '?' ? "" : ".") +
                    $" The import sent no value for {string.Join(", ", leftOut)}, because the user there is not in the " +
                    "user mapping. This can be the reason, because the target marks it as required. If it is, map the user or set a default user.";
            }

            return new MigrationError
            {
                Phase = MigrationPhase.Importing,
                EntityLogicalName = entityName,
                RecordIndex = inputIndex ?? error.Index,
                IsUnconfirmed = error.IsUnconfirmed,
                RecordId = error.RecordId,
                ErrorCode = error.ErrorCode,
                Operation = mode.ToString(),
                Message = message,
                Diagnostics = diagnostics,
                RefusedBatch = error.RefusedBatch,
                Pattern = mode switch
                {
                    _ when error.IsUnconfirmed => ImportErrorClassifier.UnconfirmedWrite,
                    ImportMode.Update => ImportErrorClassifier.MissingRecordPatternFor(
                        error.ErrorCode, error.Message, entityName, error.RecordId, confirmedSiblingIds,
                        error.SharedUpdateTargetCounts, diagnostics),
                    _ => null
                }
            };
        }

        private async Task<BulkOperationResult> ExecuteIndividualOperationsAsync(
            string entityName,
            List<Entity> records,
            ImportMode effectiveMode,
            ImportOptions options,
            EntityImportResult result,
            Func<bool>? stopRequested,
            DataverseClientOptions? clientOptions,
            CancellationToken cancellationToken,
            IReadOnlyList<int>? inputIndices = null)
        {
            var createdIds = new List<Guid>();
            var upsertCreated = 0;
            var splitKnown = effectiveMode == ImportMode.Upsert;
            var errors = new List<BulkOperationError>();
            var successCount = 0;
            var failureCount = 0;
            var notAttempted = 0;

            var client = await _connectionPool.GetClientAsync(clientOptions, cancellationToken: cancellationToken).ConfigureAwait(false);

            // A throw bypasses the normal entity/group result merge. Keep already-settled errors
            // at their original input positions, without counting successful writes twice.
            void PreserveRowErrors()
            {
                if (errors.Count == 0) return;
                result.FailureCount += errors.Count(error => !error.IsUnconfirmed);
                result.Errors = result.Errors.Concat(errors.Select(error => WriteError(
                    result, effectiveMode, error, inputIndex: inputIndices?[error.Index]))).ToArray();
            }

            Exception? primary = null;
            try
            {
                for (var i = 0; i < records.Count; i++)
                {
                    if (stopRequested?.Invoke() == true)
                    {
                        notAttempted = records.Count - i;
                        break;
                    }

                    var record = records[i];
                    var dispatched = false;
                    try
                    {
                        OrganizationRequest request = effectiveMode switch
                        {
                            ImportMode.Create => new CreateRequest { Target = record },
                            ImportMode.Update => new UpdateRequest { Target = record },
                            ImportMode.Upsert => new UpsertRequest { Target = record },
                            _ => throw new ArgumentOutOfRangeException(nameof(effectiveMode))
                        };
                        request.ApplyBypassOptions(options);
                        cancellationToken.ThrowIfCancellationRequested();
                        dispatched = true;
                        result.RecordCount++;
                        var response = await SingleWrite.SendAsync(
                            client, () => client.ExecuteAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
                        Guid newId;
                        if (effectiveMode == ImportMode.Upsert)
                        {
                            var upsertResponse = (UpsertResponse)response;
                            newId = upsertResponse.Target?.Id ?? record.Id;
                            if (!upsertResponse.Results.Contains("RecordCreated")) splitKnown = false;
                            else if (upsertResponse.RecordCreated) upsertCreated++;
                        }
                        else
                        {
                            newId = effectiveMode == ImportMode.Create ? ((CreateResponse)response).id : record.Id;
                        }

                        createdIds.Add(newId);
                        successCount++;
                        result.SuccessCount++;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        if (dispatched)
                        {
                            // The request may have reached Dataverse before the caller stopped waiting.
                            errors.Add(new BulkOperationError
                            {
                                Index = i,
                                IsUnconfirmed = true,
                                RecordId = record.Id != Guid.Empty ? record.Id : null,
                                ErrorCode = -1,
                                Message = "Write outcome unconfirmed. Verify the target before retrying. The import was cancelled while waiting for the reply."
                            });
                        }
                        result.NotAttemptedCount = Math.Max(0, result.PlannedWrites - result.RecordCount);
                        PreserveRowErrors();
                        throw;
                    }
                    // Every later record would fail the same way. A bulk write stops here too.
                    catch (Exception ex) when (SingleWrite.IsStop(ex) && !WriteTransport.IsUnconfirmed(ex))
                    {
                        if (dispatched) result.RecordCount--;
                        result.NotAttemptedCount = Math.Max(0, result.PlannedWrites - result.RecordCount);
                        PreserveRowErrors();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var detail = (ex as System.ServiceModel.FaultException<OrganizationServiceFault>)?.Detail;
                        var message = string.IsNullOrWhiteSpace(detail?.Message) ? ex.Message : detail.Message;
                        var unconfirmed = dispatched && WriteTransport.IsUnconfirmed(ex);
                        if (unconfirmed)
                        {
                            message = $"Write outcome unconfirmed. Verify the target before retrying. {message}";
                        }
                        var error = new BulkOperationError
                        {
                            Index = i,
                            IsUnconfirmed = unconfirmed,
                            RecordId = record.Id != Guid.Empty ? record.Id : null,
                            ErrorCode = detail?.ErrorCode ?? -1,
                            Message = ConnectionStringRedactor.RedactExceptionMessage(message)
                        };

                        if (!options.ContinueOnError)
                        {
                            // A stopped owner group never reaches the normal index remapping step.
                            throw new ImportFailureException(WriteError(
                                result, effectiveMode, error, inputIndex: inputIndices?[i]));
                        }

                        failureCount++;
                        errors.Add(error);
                    }
                }
            }
            catch (Exception ex)
            {
                primary = ex;
                throw;
            }
            finally
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception release)
                {
                    var diagnostic = new MigrationError
                    {
                        Phase = MigrationPhase.Importing,
                        EntityLogicalName = entityName,
                        Operation = "ReleaseClient",
                        CleanupDiagnostic = true,
                        Message = "Client release failed: " + ConnectionStringRedactor.RedactExceptionMessage(release.Message)
                    };
                    if (primary == null)
                    {
                        PreserveRowErrors();
                        if (release is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                        throw new ImportFailureException(diagnostic, cause: release);
                    }

                    // Retain the primary exception (including cancellation) while surfacing cleanup separately.
                    result.Errors = result.Errors.Append(diagnostic).ToArray();
                }
            }

            return new BulkOperationResult
            {
                SuccessCount = successCount,
                FailureCount = failureCount,
                NotAttemptedCount = notAttempted,
                CreatedIds = createdIds,
                CreatedCount = splitKnown ? upsertCreated : null,
                UpdatedCount = splitKnown ? successCount - upsertCreated : null,
                Errors = errors,
                Duration = TimeSpan.Zero
            };
        }

        private async Task<BulkOperationResult> ExecuteWithOwnerGroupingAsync(
            string entityName,
            List<Entity> preparedRecords,
            Guid?[] ownerMapping,
            BulkOperationType operationType,
            BulkOperationOptions bulkOptions,
            ImportMode effectiveMode,
            ImportOptions options,
            EntityImportResult result,
            IProgress<Dataverse.Progress.ProgressSnapshot>? progress,
            CancellationToken cancellationToken)
        {
            // Group record indices by mapped owner
            // Use Guid.Empty as sentinel for unmapped records (no impersonation)
            var groups = new Dictionary<Guid, List<int>>();
            for (int i = 0; i < preparedRecords.Count; i++)
            {
                var owner = ownerMapping[i] ?? Guid.Empty;
                if (!groups.TryGetValue(owner, out var indices))
                {
                    indices = new List<int>();
                    groups[owner] = indices;
                }
                indices.Add(i);
            }

            var mappedOwnerCount = groups.Count(g => g.Key != Guid.Empty);
            var unmappedCount = groups.TryGetValue(Guid.Empty, out var unmappedGroup) ? unmappedGroup.Count : 0;

            _logger?.LogInformation(
                "Impersonation grouping for {Entity}: {Groups} owner groups ({Owners} distinct owners, {Unmapped} unmapped)",
                entityName, groups.Count,
                mappedOwnerCount,
                unmappedCount);

            // Execute each owner group
            var allErrors = new List<BulkOperationError>();
            var mappedErrors = new List<MigrationError>();
            result.Errors = mappedErrors;
            var totalAttempted = 0;
            var totalSuccess = 0;
            var totalFailure = 0;
            var totalNotAttempted = 0;
            var wasCancelled = false;
            int? totalCreated = null;
            int? totalUpdated = null;
            var incompleteSplit = false;

            foreach (var (ownerId, indices) in groups)
            {
                var groupRecords = indices.Select(i => preparedRecords[i]).ToList();
                var clientOptions = ownerId != Guid.Empty
                    ? new DataverseClientOptions { CallerId = ownerId }
                    : null;

                BulkOperationResult groupResult;
                if (options.UseBulkApis)
                {
                    groupResult = await _prober.ExecuteWithProbeAsync(
                        entityName,
                        groupRecords,
                        operationType,
                        bulkOptions,
                        clientOptions,
                        async (_, recs) => await ExecuteIndividualOperationsAsync(
                            entityName, recs.ToList(), effectiveMode, options, result, bulkOptions.StopRequested, clientOptions, cancellationToken, indices).ConfigureAwait(false),
                        progress,
                        cancellationToken,
                        partial => PreservePartial(result, effectiveMode, partial, indices)).ConfigureAwait(false);
                }
                else
                {
                    groupResult = await ExecuteIndividualOperationsAsync(
                        entityName, groupRecords, effectiveMode, options, result, bulkOptions.StopRequested, clientOptions, cancellationToken, indices).ConfigureAwait(false);
                }

                totalAttempted += groupResult.TotalCount;
                totalSuccess += groupResult.SuccessCount;
                totalFailure += groupResult.FailureCount;
                totalNotAttempted += groupResult.NotAttemptedCount;
                wasCancelled |= groupResult.WasCancelled;

                // Remap error indices back to original positions
                foreach (var error in groupResult.Errors)
                {
                    allErrors.Add(new BulkOperationError
                    {
                        Index = error.Index < indices.Count ? indices[error.Index] : error.Index,
                        IsUnconfirmed = error.IsUnconfirmed,
                        RecordId = error.RecordId,
                        ErrorCode = error.ErrorCode,
                        Message = error.Message,
                        FieldName = error.FieldName,
                        FieldValueDescription = error.FieldValueDescription,
                        SharedUpdateTargetCounts = error.SharedUpdateTargetCounts,
                        RefusedBatch = error.RefusedBatch,
                        Diagnostics = error.Diagnostics
                    });
                }

                incompleteSplit |= groupResult.SuccessCount > 0 &&
                    (!groupResult.CreatedCount.HasValue || !groupResult.UpdatedCount.HasValue);
                if (groupResult.CreatedCount.HasValue)
                {
                    totalCreated = (totalCreated ?? 0) + groupResult.CreatedCount.Value;
                }
                if (groupResult.UpdatedCount.HasValue)
                {
                    totalUpdated = (totalUpdated ?? 0) + groupResult.UpdatedCount.Value;
                }

                // Replace the snapshot with cumulative group totals. Individual fallback writes
                // already updated it in flight, so adding here would count the same rows twice.
                result.RecordCount = totalAttempted;
                result.NotAttemptedCount = totalNotAttempted;
                result.SuccessCount = totalSuccess;
                result.FailureCount += ConfirmedFailures(groupResult);
                result.CreatedCount = incompleteSplit ? null : totalCreated;
                result.UpdatedCount = incompleteSplit ? null : totalUpdated;
                if (groupResult.Errors.Count > 0)
                {
                    var remapped = allErrors.GetRange(allErrors.Count - groupResult.Errors.Count, groupResult.Errors.Count);
                    mappedErrors.AddRange(WriteErrors(result, effectiveMode, remapped));
                }
                if (groupResult.WasCancelled || (!options.ContinueOnError && !groupResult.IsSuccess))
                {
                    totalNotAttempted = preparedRecords.Count - totalAttempted;
                    break;
                }
            }

            return new BulkOperationResult
            {
                SuccessCount = totalSuccess,
                FailureCount = totalFailure,
                NotAttemptedCount = totalNotAttempted,
                WasCancelled = wasCancelled,
                Errors = allErrors,
                Duration = TimeSpan.Zero,
                CreatedCount = incompleteSplit ? null : totalCreated,
                UpdatedCount = incompleteSplit ? null : totalUpdated
            };
        }

        internal static BulkOperationType ToBulkOperationType(ImportMode mode)
        {
            ImportPlanGuard.ValidateMode(mode);
            return mode switch
            {
                ImportMode.Create => BulkOperationType.Create,
                ImportMode.Update => BulkOperationType.Update,
                ImportMode.Upsert => BulkOperationType.Upsert,
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
        }

        /// <summary>The key column of a table. For activities, such as a task, it is not named after the table (#2447).</summary>
        internal static string PrimaryKeyOf(MigrationSchema schema, string table) =>
            schema.Entities.FirstOrDefault(e => e.LogicalName.Equals(table, StringComparison.OrdinalIgnoreCase))?.PrimaryIdField
                is { Length: > 0 } key ? key : $"{table}id";

        private Entity PrepareRecordForImport(
            Entity source,
            Entity record,
            HashSet<string> deferredFields,
            IReadOnlyDictionary<string, FieldValidity> fieldMetadata,
            ImportContext context,
            ImportOptions options,
            ImportMode effectiveMode,
            List<(string Field, EntityReference Team)> teamsNotImported,
            List<string> usersLeftOut,
            out bool ownerLeftOut)
        {
            ownerLeftOut = false;
            var prepared = new Entity(record.LogicalName);
            prepared.Id = record.Id; // Keep original ID for mapping

            // UpsertMultiple requires the primary key as an attribute, not just Entity.Id
            // Entity.Id is ignored during creation; must add as attribute for deterministic IDs
            if (record.Id != Guid.Empty)
            {
                prepared[PrimaryKeyOf(context.Data.Schema, record.LogicalName)] = record.Id;
            }

            foreach (var attr in record.Attributes)
            {
                // A deferred column can hold both values that wait and values that do not.
                // A null waits for nothing: it is sent, and clears the lookup.
                if (deferredFields.Contains(attr.Key) && attr.Value is EntityReference candidate &&
                    context.Lookups!.Defers(record.LogicalName, attr.Key, candidate))
                {
                    context.Lookups.HoldBack(source, attr.Key, candidate);
                    continue;
                }

                // Skip owner fields if stripping is enabled
                if (options.StripOwnerFields && IsOwnerField(attr.Key))
                {
                    continue;
                }

                // Skip fields that are not valid for the current operation based on target metadata
                if (!_schemaValidator.ShouldIncludeField(attr.Key, effectiveMode, fieldMetadata, out _))
                {
                    continue;
                }

                // Remap entity references
                if (attr.Value is EntityReference er)
                {
                    if (context.Lookups!.LeavesOwnerOut(attr.Key, er))
                    {
                        ownerLeftOut = true;
                        continue;
                    }

                    // As in the deferred phase, a user this import wrote is sent (#2603).
                    if (context.Lookups.LeavesUserOut(er) && !context.TryGetWrittenId(er.LogicalName, er.Id, out _))
                    {
                        usersLeftOut.Add(attr.Key);
                        continue;
                    }

                    var mappedRef = RemapUser(er, options);
                    if (mappedRef == null)
                    {
                        if (context.TryGetWrittenId(er.LogicalName, er.Id, out var referencedId))
                            mappedRef = new EntityReference(er.LogicalName, referencedId);
                        else if (!context.WrittenRecords!.HasUnconfirmedAttempt(er.LogicalName, er.Id))
                            mappedRef = new EntityReference(er.LogicalName, er.Id);
                    }
                    if (mappedRef == null)
                    {
                        var required = context.Lookups!.IsRequired(record.LogicalName, attr.Key) || context.Data.Schema.Entities
                            .FirstOrDefault(t => t.LogicalName.Equals(record.LogicalName, StringComparison.OrdinalIgnoreCase))?
                            .Fields.Any(f => f.IsRequired && f.LogicalName.Equals(attr.Key, StringComparison.OrdinalIgnoreCase)) == true;
                        var message = $"Unresolved lookup {record.LogicalName}.{attr.Key} on {record.Id}: " +
                            $"{er.LogicalName}/{er.Id} has no confirmed write in this import.";
                        if (required || !options.SkipUnresolvedLookups)
                            throw new ImportFailureException(new MigrationError
                            {
                                EntityLogicalName = record.LogicalName, RecordId = record.Id,
                                Phase = MigrationPhase.Importing, Pattern = UnresolvedLookupException.ErrorPattern,
                                Message = message
                            });
                        context.Warnings.AddWarning(new ImportWarning
                        {
                            Code = ImportWarningCodes.UnresolvedLookupSkipped, Entity = record.LogicalName,
                            Message = message, Impact = "Optional lookup omitted."
                        });
                        mappedRef = null;
                    }
                    if (IsTeamReference(er.LogicalName) && mappedRef?.Id == er.Id)
                    {
                        teamsNotImported.Add((attr.Key, er));
                    }
                    if (mappedRef != null)
                    {
                        prepared[attr.Key] = mappedRef;
                    }
                    // If null, skip the field (can't be mapped)
                }
                else
                {
                    prepared[attr.Key] = attr.Value;
                }
            }

            // Force team.isdefault to false to prevent conflicts with existing default teams
            // This matches CMT behavior - default teams should not be imported as defaults
            if (record.LogicalName.Equals(EntityNames.Team, StringComparison.OrdinalIgnoreCase) &&
                prepared.Contains(AttributeNames.IsDefault))
            {
                prepared[AttributeNames.IsDefault] = false;
            }

            return prepared;
        }

        /// <summary>
        /// Determines if a field is an owner-related field that should be stripped
        /// when importing to a different environment.
        /// </summary>
        private static bool IsOwnerField(string fieldName)
        {
            return fieldName.Equals("ownerid", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("createdby", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("modifiedby", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("createdonbehalfby", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("modifiedonbehalfby", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("owninguser", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("owningteam", StringComparison.OrdinalIgnoreCase) ||
                   fieldName.Equals("owningbusinessunit", StringComparison.OrdinalIgnoreCase);
        }

        private EntityReference? RemapUser(EntityReference er, ImportOptions options)
        {
            if (IsSystemUserReference(er.LogicalName) && options.UserMappings != null)
            {
                if (options.UserMappings.TryGetMappedUserId(er.Id, out var mappedUserId))
                {
                    return new EntityReference(er.LogicalName, mappedUserId);
                }

                if (options.UserMappings.IdentityConflicts.TryGetValue(er.Id, out var acknowledged))
                {
                    if (!acknowledged || !options.AcknowledgedUserId.HasValue)
                    {
                        throw new InvalidOperationException($"Unresolved identity conflict for source user {er.Id}.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
                    }

                    return new EntityReference(EntityNames.SystemUser, options.AcknowledgedUserId.Value);
                }

            }

            return null;
        }

        private static bool IsSystemUserReference(string entityLogicalName)
        {
            return entityLogicalName.Equals(EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTeamReference(string entityLogicalName)
        {
            return entityLogicalName.Equals(EntityNames.Team, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Reports the team references whose team was not written, one warning per entity, ordered by tier
        /// and entity name. Call only after every entity write has ended: a team can be written in the same
        /// tier as, or a later tier than, the records that reference it.
        /// </summary>
        private static void ReportUnwrittenTeamReferences(
            IEnumerable<TeamReferenceTally> teamReferences,
            ImportContext context,
            IWarningCollector warnings,
            bool unwinding = false)
        {
            foreach (var tally in TeamReferenceTally.Merge(teamReferences)
                .OrderBy(t => t.TierNumber)
                .ThenBy(t => t.EntityName, StringComparer.Ordinal))
            {
                tally.RemoveWrittenTeams(context);
                ReportTeamsNotImported(tally.EntityName, tally, warnings, context.Progress, unwinding);
            }
        }

        /// <summary>
        /// Lists, without ids, the teams an entity's records reference that this import does not write.
        /// Such a reference is sent with the source team id, and if the target has no team with that id,
        /// Dataverse rejects the record.
        /// </summary>
        private static void ReportTeamsNotImported(
            string entityName,
            TeamReferenceTally tally,
            IWarningCollector warnings,
            IProgressReporter progress,
            bool unwinding)
        {
            if (tally.IsEmpty)
            {
                return;
            }

            var recordCount = tally.CountRecords();
            const int maxTeamsShown = 10;
            var named = tally.Teams.Where(t => !string.IsNullOrWhiteSpace(t.Name)).ToList();
            var unnamed = tally.Teams.Where(t => string.IsNullOrWhiteSpace(t.Name)).ToList();

            var parts = named
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .Take(maxTeamsShown)
                .Select(t => $"\"{t.Name}\" ({string.Join(", ", t.Fields)}; {t.RecordCount} record(s))")
                .ToList();
            if (named.Count > maxTeamsShown)
            {
                parts.Add($"{named.Count - maxTeamsShown} more named team(s)");
            }

            if (unnamed.Count > 0)
            {
                var unnamedRecords = unnamed.SelectMany(t => t.Records).Distinct().Count();
                parts.Add(unnamed.Count == 1
                    ? $"1 team with no name in the data ({unnamedRecords} record(s))"
                    : $"{unnamed.Count} teams with no name in the data ({unnamedRecords} record(s))");
            }

            var message =
                $"{recordCount} record(s) reference a team that this import does not write: " +
                $"{string.Join(", ", parts)}. A team is not resolved through the user mapping; the team " +
                "reference is sent unchanged. If the target has no team with that id, Dataverse rejects the " +
                "record and it fails; in a bulk write, the other records sent in the same batch can fail " +
                "with it.";

            warnings.AddWarning(new ImportWarning
            {
                Code = ImportWarningCodes.TeamReferenceNotImported,
                Entity = entityName,
                Message = message,
                Impact = $"{recordCount} record(s) fail if the team does not exist in the target"
            });

            var notice = new ProgressEventArgs
            {
                Phase = MigrationPhase.Importing,
                Message = $"Warning: {entityName}: {message}"
            };
            // The warning is already recorded. While an import failure unwinds, the notice is secondary.
            if (unwinding)
                TryNotify(() => progress.Report(notice));
            else
                progress.Report(notice);
        }

        /// <summary>
        /// The non-deferred team references of one entity's records, by team. Filled by the one worker that
        /// prepares the entity, and read only after all entity workers have ended.
        /// </summary>
        private sealed class TeamReferenceTally
        {
            private readonly Dictionary<Guid, TeamEntry> _teams = new();

            public TeamReferenceTally(string entityName, int tierNumber)
            {
                EntityName = entityName;
                TierNumber = tierNumber;
            }

            // The rows of a table can come in several parts, each with ordinals of its own.
            public static IEnumerable<TeamReferenceTally> Merge(IEnumerable<TeamReferenceTally> parts) =>
                parts.GroupBy(part => (part.EntityName, part.TierNumber)).Select(table =>
                {
                    var merged = new TeamReferenceTally(table.Key.EntityName, table.Key.TierNumber);
                    var first = 0;
                    foreach (var part in table)
                    {
                        foreach (var (id, entry) in part._teams)
                        {
                            foreach (var field in entry.Fields)
                                merged.Add(null, field, new EntityReference(EntityNames.Team, id) { Name = entry.Name });
                            merged._teams[id].Records.UnionWith(entry.Records.Select(record => first + record));
                        }
                        first += part._teams.Values.SelectMany(entry => entry.Records).DefaultIfEmpty(-1).Max() + 1;
                    }
                    return merged;
                });

            public string EntityName { get; }

            public int TierNumber { get; }

            public bool IsEmpty => _teams.Count == 0;

            public IEnumerable<TeamEntry> Teams => _teams.Values;

            // A team counts as written only by the rule the deferred lookups use: a team in the data
            // whose write failed, or whose outcome is unknown, is not written.
            public void RemoveWrittenTeams(ImportContext context)
            {
                var written = _teams.Keys
                    .Where(id => context.TryGetWrittenId(EntityNames.Team, id, out _))
                    .ToList();
                foreach (var id in written)
                {
                    _teams.Remove(id);
                }
            }

            // A record that references several of the teams counts once.
            public int CountRecords() => _teams.Values.SelectMany(t => t.Records).Distinct().Count();

            public void Add(int? recordOrdinal, string fieldName, EntityReference team)
            {
                if (!_teams.TryGetValue(team.Id, out var entry))
                {
                    entry = new TeamEntry();
                    _teams[team.Id] = entry;
                }

                if (string.IsNullOrWhiteSpace(entry.Name) && !string.IsNullOrWhiteSpace(team.Name))
                {
                    entry.Name = team.Name;
                }

                entry.Fields.Add(fieldName);
                if (recordOrdinal is int ordinal) entry.Records.Add(ordinal);
            }

            public sealed class TeamEntry
            {
                public string? Name { get; set; }

                public SortedSet<string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);

                public HashSet<int> Records { get; } = new();

                public int RecordCount => Records.Count;
            }
        }
    }
}
