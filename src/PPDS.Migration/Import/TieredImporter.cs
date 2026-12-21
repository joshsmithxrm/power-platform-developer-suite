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
    public class TieredImporter : IImporter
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
        private readonly IPluginStepManager? _pluginStepManager;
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
            _pluginStepManager = pluginStepManager;
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<ImportResult> ImportAsync(
            string dataPath,
            ImportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default)
        {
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

            return await ImportAsync(data, plan, options, progress, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<ImportResult> ImportAsync(
            MigrationData data,
            ExecutionPlan plan,
            ImportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (plan == null) throw new ArgumentNullException(nameof(plan));

            progress ??= IProgressReporter.Silent;
            options ??= _defaultOptions;

            if (options.ImpersonateOwners && options.UserMappings == null)
            {
                throw new InvalidOperationException(
                    "ImpersonateOwners requires UserMappings to be configured. " +
                    "Provide a user mapping file with source-to-target user ID mappings.");
            }

            var stopwatch = Stopwatch.StartNew();
            var idMappings = new IdMappingCollection();
            var entityResults = new ConcurrentBag<EntityImportResult>();
            var errors = new ConcurrentBag<MigrationError>();
            var warnings = new WarningCollector();

            _logger?.LogInformation("Starting tiered import: {Tiers} tiers, {Records} records",
                plan.TierCount, data.TotalRecordCount);

            ReportResolveExternalLookupsNotSupported(options, progress, warnings);

            // Load and validate schema
            var targetFieldMetadata = await ValidateSchemaAndHandleMissingColumnsAsync(
                data, options, progress, warnings, cancellationToken).ConfigureAwait(false);

            if (options.UserMappings?.IdentityConflicts.Count > 0)
            {
                options = await IdentityConflictGuard.ResolveAsync(data, plan, options, targetFieldMetadata,
                    _schemaValidator, _recordFilters, _connectionPool, cancellationToken).ConfigureAwait(false);
            }

            // context.Progress is the caller's reporter itself. Only the file, state-transition and
            // relationship notifications and Complete go through context.TrackedProgress, which records, by
            // reference, what the observer throws. Receipts, Error and the plugin restoration notice use the
            // caller's reporter directly; the restoration notice's exception is recorded by reference too.
            var observers = new ObserverFailureTracker();
            var relationshipOutcomes = new RelationshipTally();
            var deferredOutcomes = new DeferredTally();

            // Create shared import context for phase processors
            var context = new ImportContext(data, plan, options, idMappings, targetFieldMetadata, progress)
            {
                OutputManager = options.OutputManager,
                Warnings = warnings,
                WrittenRecords = new WrittenRecordSet(),
                ObserverFailures = observers,
                RelationshipOutcomes = relationshipOutcomes,
                DeferredOutcomes = deferredOutcomes
            };

            // Opening the report set can fail. Do it after validation and before changing the target.
            options.OutputManager?.BeginImport();

            // Disable plugins on entities with disableplugins=true
            var disabledPluginSteps = await DisablePluginsForImportAsync(
                data, options, progress, cancellationToken).ConfigureAwait(false);

            // A completion callback may throw after cleanup. All exit paths must
            // observe the same restoration attempt, including its warnings. The task yields the
            // cancellation or I/O failure the restoration notice threw, if any, after restoration ran.
            // Only the success path raises it, so an earlier exception or cancellation is never replaced.
            Task<ExceptionDispatchInfo?>? restoration = null;
            Task<ExceptionDispatchInfo?> RestoreOnceAsync() => restoration ??=
                EnablePluginsAfterImportAsync(disabledPluginSteps, progress, warnings, observers);

            // Retain completed phase outcomes if a later callback or checkpoint fails.
            var completedTiers = 0;
            var stoppedDuringWrites = false;
            PhaseResult? deferredResult = null;
            PhaseResult? relationshipResult = null;
            var fileErrors = new List<MigrationError>();
            var fileWarningAdded = false;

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

            ImportResult InterruptedResult(Exception exception, bool streamFailed, bool observerFailed = false)
            {
                // Recover the file errors when cancellation, a broken stream or an observer failure after
                // a file rejection prevents the phase result from reaching the caller.
                if (fileErrors.Count > 0 &&
                    (streamFailed || observerFailed || exception is OperationCanceledException))
                {
                    foreach (var error in fileErrors)
                        errors.Add(error);
                    AddFileUploadWarning();
                }

                // Associations settled before a report write failure, an observer failure or a
                // cancellation stopped the relationship phase keep their counts, in the phase's units.
                // Any other failure keeps the phase's own outcome (#1945): nothing is inferred for it.
                var relationships = relationshipResult;
                if (relationships == null &&
                    (streamFailed || exception is OperationCanceledException || observers.SourceOf(exception) != null))
                {
                    relationships = relationshipOutcomes.Snapshot();
                }

                // Deferred updates confirmed before this import's own report write failure or a cancellation
                // stopped the deferred phase keep their count, and the unresolved lookups it had already found
                // (with ContinueOnError) keep their errors, once. The phase never returned, so ErrorCallback was
                // not called for them and is not called now. Once the phase has returned, its own result and
                // the rows already added are used instead. The same snapshot is taken for the two strict stops the
                // phase marked by reference (#2218): an ordinary client release failure after a confirmed update,
                // whose error row is then a diagnostic rather than a failed record, and an ordinary rejection whose
                // release was interrupted. Any other failure keeps the phase's own outcome (#1945).
                var deferred = deferredResult;
                var markedDeferredStop = deferred == null && deferredOutcomes.IsMarkedStop(exception);
                if (deferred == null &&
                    (streamFailed || exception is OperationCanceledException || markedDeferredStop))
                {
                    deferred = deferredOutcomes.Snapshot();
                    foreach (var error in deferred.Errors)
                        errors.Add(error);
                }

                return BuildFailureResult(
                    completedTiers, stoppedDuringWrites, entityResults, errors, warnings,
                    data.TotalRecordCount, stopwatch.Elapsed,
                    deferred, relationships, exception, streamFailed, options, progress,
                    observerFailed,
                    cleanupDiagnostic: markedDeferredStop && deferredOutcomes.IsCleanupStop(exception));
            }

            try
            {
                // Phase 1: Process tiers
                var teamReferences = new ConcurrentBag<TeamReferenceTally>();
                try
                {
                    await ProcessTiersAsync(
                        context, entityResults, errors, warnings, teamReferences,
                        () => completedTiers++, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stoppedDuringWrites = true;
                    // The failure result carries the warning too. A progress observer failing
                    // while this exception unwinds must not replace it.
                    ReportUnwrittenTeamReferences(teamReferences, context, warnings, unwinding: true);
                    throw;
                }
                var totalImported = entityResults.Sum(r => r.SuccessCount);
                var phase1Duration = stopwatch.Elapsed;

                ReportUnwrittenTeamReferences(teamReferences, context, warnings);

                // Phase 2: Process deferred fields
                context.OutputManager?.LogProgress("Starting deferred fields phase");
                deferredResult = await _deferredFieldProcessor.ProcessAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                var phase2Duration = deferredResult.Duration;

                // Records that failed because a deferred lookup could not be resolved
                // Capture the phase outcome before any progress or error sink can fail.
                foreach (var error in deferredResult.Errors)
                    errors.Add(error);

                if (options.ErrorCallback is { } reportError)
                {
                    foreach (var error in deferredResult.Errors)
                        reportError(error);
                }

                // Phase 2.5: Upload file column data (before state transitions —
                // records must still be mutable; closed/inactive records reject file uploads)
                PhaseResult fileColumnResult;
                if (_fileColumnProcessor != null && data.FileData.Count > 0)
                {
                    context.OutputManager?.LogProgress("Starting file column upload phase");
                    fileColumnResult = await _fileColumnProcessor.ProcessAsync(context, fileErrors, cancellationToken)
                        .ConfigureAwait(false);
                    AddFileUploadWarning();
                    if (fileErrors.Count > 0)
                        observers.MarkFileRejectionSettled();
                }
                else
                {
                    fileColumnResult = PhaseResult.Skipped();
                }

                // Phase 3: Process state transitions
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

                // Run post-import handlers after state transitions
                foreach (var handler in _postImportHandlers)
                {
                    foreach (var entitySchema in data.Schema.Entities)
                    {
                        if (handler.CanHandle(entitySchema.LogicalName))
                        {
                            try
                            {
                                await handler.ExecuteAsync(entitySchema.LogicalName, context, cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            // This import's own report-write failure is not a handler failure. It stops
                            // the import with the report handling, with or without a file rejection.
                            catch (Exception ex) when (ex is not OperationCanceledException &&
                                                       options.OutputManager?.IdentifyWriteFailure(ex) == null)
                            {
                                _logger?.LogWarning(ex,
                                    "Post-import handler {Handler} failed for entity {Entity}",
                                    handler.GetType().Name, entitySchema.LogicalName);
                            }
                        }
                    }
                }

                // Phase 4: Process M2M relationships
                observers.Observe(() => context.OutputManager?.LogProgress("Starting M2M relationships phase"),
                    ObserverSource.Progress);
                relationshipResult = await _relationshipProcessor.ProcessAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                var phase4Duration = relationshipResult.Duration;

                stopwatch.Stop();

                _logger?.LogInformation("Import phases processed: {Records} imported, {Deferred} deferred, {Transitions} transitions, {M2M} relationships, {Files} files in {Duration}",
                    totalImported, deferredResult.SuccessCount, stateTransitionResult.SuccessCount, relationshipResult.SuccessCount, fileColumnResult.SuccessCount, stopwatch.Elapsed);

                // D5: re-enable plugins before building the result so any re-enable
                // warnings (PluginStepReenableException → per-step warnings) are
                // captured in ImportResult.Warnings.
                // If the restoration notice threw a cancellation or an I/O failure, restoration still ran
                // once. With nothing earlier propagating, that same exception object is the first one and
                // now takes its established handling below instead of Complete: a cancellation is rethrown
                // after the partial receipt, this import's own report failure takes the report handling, and
                // any other I/O failure takes the error handling (an observer failure after a file rejection).
                if (await RestoreOnceAsync().ConfigureAwait(false) is { } restorationNoticeFailure)
                    restorationNoticeFailure.Throw();

                // Complete goes through the internal tracked reporter, so a failure there is recognized
                // like any other observer failure after a file rejection.
                return BuildImportResult(
                    plan, entityResults, errors, warnings,
                    totalImported, data.TotalRecordCount, CountSkipTableRecords(data), deferredResult, relationshipResult,
                    stopwatch.Elapsed, phase1Duration, phase2Duration, phase4Duration,
                    options, context.TrackedProgress);
            }
            catch (OperationCanceledException cancellation)
            {
                stopwatch.Stop();
                await RestoreOnceAsync().ConfigureAwait(false);
                // Do not write an error row for cancellation or replace the original exception.
                if (progress is IProgress<ImportResult> receiver)
                    TryNotify(() => receiver.Report(InterruptedResult(cancellation, streamFailed: false)));
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger?.LogError(ex, "Import failed");

                if (ex is UnresolvedLookupException unresolved)
                {
                    foreach (var error in unresolved.Errors)
                        errors.Add(error);
                }

                // Same as happy path: re-enable before building the failure result
                // so post-import plugin state is visible in the surfaced warnings.
                await RestoreOnceAsync().ConfigureAwait(false);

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
            finally
            {
                // Also restore if failure handling itself was interrupted.
                await RestoreOnceAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// <see cref="ImportOptions.ResolveExternalLookups"/> is accepted but has no effect. When it is set, say so
        /// once per import instead of ignoring it silently. Filtering, mapping and deferral do not read it (#2060).
        /// </summary>
        private static void ReportResolveExternalLookupsNotSupported(
            ImportOptions options,
            IProgressReporter progress,
            IWarningCollector warnings)
        {
            if (!options.ResolveExternalLookups)
            {
                return;
            }

            const string message =
                "--resolve-lookups currently has no effect. Lookups to records outside the imported data are " +
                "not resolved by name and are handled by the other import rules exactly as if this option " +
                "were not set.";

            warnings.AddWarning(new ImportWarning
            {
                Code = ImportWarningCodes.ResolveExternalLookupsNotSupported,
                Message = message,
                Impact = "Option ignored"
            });

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = $"Warning: {message}"
            });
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
        /// Disables plugins on entities marked with disableplugins=true.
        /// </summary>
        private async Task<IReadOnlyList<Guid>> DisablePluginsForImportAsync(
            MigrationData data,
            ImportOptions options,
            IProgressReporter progress,
            CancellationToken cancellationToken)
        {
            if (!options.RespectDisablePluginsSetting || _pluginStepManager == null)
            {
                return Array.Empty<Guid>();
            }

            // A table marked importMode="skip" is never written, so its plugin steps
            // are left alone even when the schema sets disableplugins on it.
            var entitiesToDisablePlugins = data.Schema.Entities
                .Where(e => e.DisablePlugins && e.ObjectTypeCode.HasValue && e.ImportMode != ImportMode.Skip)
                .Select(e => e.ObjectTypeCode!.Value)
                .ToList();

            if (entitiesToDisablePlugins.Count == 0)
            {
                return Array.Empty<Guid>();
            }

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Analyzing,
                Message = $"Disabling plugins for {entitiesToDisablePlugins.Count} entities..."
            });

            var disabledPluginSteps = await _pluginStepManager.GetActivePluginStepsAsync(
                entitiesToDisablePlugins, cancellationToken).ConfigureAwait(false);

            if (disabledPluginSteps.Count > 0)
            {
                await _pluginStepManager.DisablePluginStepsAsync(
                    disabledPluginSteps, cancellationToken).ConfigureAwait(false);

                _logger?.LogInformation("Disabled {Count} plugin steps", disabledPluginSteps.Count);
            }

            return disabledPluginSteps;
        }

        /// <summary>
        /// Re-enables plugins that were disabled during import, exactly once per call, even if the notice
        /// before it throws. Returns the cancellation or I/O failure the restoration notice threw, if any,
        /// after restoration has been attempted.
        /// </summary>
        private async Task<ExceptionDispatchInfo?> EnablePluginsAfterImportAsync(
            IReadOnlyList<Guid> disabledPluginSteps,
            IProgressReporter progress,
            IWarningCollector warnings,
            ObserverFailureTracker observers)
        {
            if (disabledPluginSteps.Count == 0 || _pluginStepManager == null)
            {
                return null;
            }

            // A broken progress sink must not prevent restoration or hide the original cancellation,
            // operation failure or report failure. A cancellation or I/O failure the notice throws (this
            // import's own report-write failure, another report's, or any other IOException) is kept, not
            // swallowed: the caller raises the same object after restoration unless an earlier exception or
            // cancellation is already propagating. It is recorded by reference like the other progress
            // notifications, so after a settled file rejection it is an observer failure, not an operation
            // failure. Any other failure of the notice is dropped, as before.
            ExceptionDispatchInfo? noticeFailure = null;
            try
            {
                observers.Observe(() => progress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Complete,
                    Message = $"Re-enabling {disabledPluginSteps.Count} plugin steps..."
                }), ObserverSource.Progress);
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException)
            {
                noticeFailure = ExceptionDispatchInfo.Capture(ex);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Progress observer failed on the plugin re-enable notice");
            }

            try
            {
                await _pluginStepManager.EnablePluginStepsAsync(
                    disabledPluginSteps, CancellationToken.None).ConfigureAwait(false);

                _logger?.LogInformation("Re-enabled {Count} plugin steps", disabledPluginSteps.Count);
            }
            catch (PluginStepReenableException ex)
            {
                // D5: per-step failures are surfaced explicitly so callers can detect
                // that some plugin steps remain disabled post-import.
                _logger?.LogError(ex,
                    "Failed to re-enable {FailedCount}/{TotalCount} plugin steps — they remain disabled",
                    ex.Failures.Count, disabledPluginSteps.Count);

                foreach (var (stepId, error) in ex.Failures)
                {
                    warnings.AddWarning(new ImportWarning
                    {
                        Code = ImportWarningCodes.PluginReenableFailed,
                        Message = $"Plugin step {stepId} could not be re-enabled: {error.Message}",
                        Impact = "This plugin step remains disabled."
                    });
                }

                // Also emit a roll-up warning for dashboards/aggregators.
                warnings.AddWarning(new ImportWarning
                {
                    Code = ImportWarningCodes.PluginReenableFailed,
                    Message = $"{ex.Failures.Count} of {disabledPluginSteps.Count} plugin step(s) failed to re-enable after import.",
                    Impact = $"{ex.Failures.Count} plugin step(s) remain disabled and must be re-enabled manually."
                });
            }
            catch (Exception ex)
            {
                // Bulk/pool/token failure — no per-step detail available. Surface everything.
                _logger?.LogError(ex,
                    "Failed to re-enable plugin steps — {Count} step(s) may remain disabled",
                    disabledPluginSteps.Count);
                warnings.AddWarning(new ImportWarning
                {
                    Code = ImportWarningCodes.PluginReenableFailed,
                    Message = $"Failed to re-enable {disabledPluginSteps.Count} plugin steps: {ex.Message}",
                    Impact = $"{disabledPluginSteps.Count} plugin step(s) may remain disabled and must be re-enabled manually."
                });
            }

            return noticeFailure;
        }

        /// <summary>
        /// Processes all tiers sequentially, importing entities within each tier in parallel.
        /// </summary>
        private async Task ProcessTiersAsync(
            ImportContext context,
            ConcurrentBag<EntityImportResult> entityResults,
            ConcurrentBag<MigrationError> errors,
            IWarningCollector warnings,
            ConcurrentBag<TeamReferenceTally> teamReferences,
            Action tierCompleted,
            CancellationToken cancellationToken)
        {
            var totalEntities = context.Data.EntityData.Count;
            var overallTotal = context.Data.TotalRecordCount;
            long overallProcessed = 0;

            void PublishResult(EntityImportResult result)
            {
                entityResults.Add(result);
                // Retain every outcome before a failing stream or callback can stop delivery.
                foreach (var error in result.Errors)
                    errors.Add(error);
                if (context.Options.ErrorCallback is { } reportError)
                {
                    foreach (var error in result.Errors)
                        reportError(error);
                }
            }

            foreach (var tier in context.Plan.Tiers)
            {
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

                await Parallel.ForEachAsync(
                    tier.Entities,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = context.Options.MaxParallelEntities,
                        CancellationToken = cancellationToken
                    },
                    async (entityName, ct) =>
                    {
                        if (!context.Data.EntityData.TryGetValue(entityName, out var records) || records.Count == 0)
                        {
                            return;
                        }

                        // Check per-entity import mode override (AC-37, AC-38)
                        var entitySchema = context.Data.Schema.Entities
                            .FirstOrDefault(e => e.LogicalName.Equals(entityName, StringComparison.OrdinalIgnoreCase));
                        if (entitySchema?.ImportMode == ImportMode.Skip)
                        {
                            _logger?.LogInformation("Skipping entity {Entity} (ImportMode=Skip)", entityName);
                            return;
                        }

                        // Determine effective import mode for this entity
                        var effectiveMode = entitySchema?.ImportMode ?? context.Options.Mode;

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
                            await ImportEntityAsync(
                                result, records, deferredFields, entityFieldMetadata, context,
                                effectiveMode, warnings, teamReferences, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            result.Success = false;
                            if (ex is ImportFailureException failure)
                            {
                                if (failure.Error.IsRecordFailure) result.FailureCount++;
                                result.NotAttemptedCount = Math.Max(0, result.PlannedWrites - result.RecordCount);
                                result.Errors = result.Errors.Where(e => !e.CleanupDiagnostic)
                                    .Append(failure.Error).Concat(result.Errors.Where(e => e.CleanupDiagnostic)).ToArray();
                            }
                            if (result.RecordCount > 0 || result.Errors.Count > 0)
                            {
                                result.Duration = entityStopwatch.Elapsed;
                                PublishResult(result);
                            }
                            throw;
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
                            var errorSummary = result.Errors.FirstOrDefault()?.Message ?? "Multiple errors";
                            context.OutputManager?.LogEntityError(entityName, result.FailureCount, errorSummary);
                        }
                    }).ConfigureAwait(false);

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
            ExecutionPlan plan,
            ConcurrentBag<EntityImportResult> entityResults,
            ConcurrentBag<MigrationError> errors,
            IWarningCollector warnings,
            int totalImported,
            int sourceRecordCount,
            int skippedRecordCount,
            PhaseResult deferredResult,
            PhaseResult relationshipResult,
            TimeSpan duration,
            TimeSpan phase1Duration,
            TimeSpan phase2Duration,
            TimeSpan phase3Duration,
            ImportOptions options,
            IProgressReporter progress)
        {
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

            var result = new ImportResult
            {
                Success = errors.IsEmpty && !reportIncomplete && entityResults.All(r => r.Success)
                    && recordsNotAttempted == 0 && deferredNotAttempted == 0 && deferredResult.UnconfirmedCount == 0,
                TiersProcessed = plan.TierCount,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = totalImported,
                RecordsUpdated = deferredResult.SuccessCount,
                RecordsNotAttempted = recordsNotAttempted,
                RecordsUnconfirmed = entityResults.Sum(r => r.UnconfirmedCount),
                DeferredUpdatesUnconfirmed = deferredResult.UnconfirmedCount,
                DeferredUpdatesNotAttempted = deferredNotAttempted,
                RelationshipsProcessed = relationshipResult.SuccessCount,
                RelationshipsFailed = relationshipResult.FailureCount,
                UnresolvedLookupFailures = deferredResult.Errors.Count(e => !e.IsUnconfirmed),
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

            var totalCreated = hasCreated ? (int?)createdAgg : null;
            var totalUpdated = hasUpdated ? (int?)updatedAgg : null;
            var totalFailureCount = recordFailureCount + relationshipResult.FailureCount + result.UnresolvedLookupFailures;

            progress.Complete(new MigrationResult
            {
                Success = result.Success,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = result.RecordsImported,
                RecordsProcessed = result.RecordsImported + result.RecordsUpdated + totalFailureCount
                    + relationshipResult.SuccessCount + result.Errors.Count(error => error.IsUnconfirmed),
                SuccessCount = result.RecordsImported + result.RecordsUpdated + relationshipResult.SuccessCount,
                FailureCount = totalFailureCount,
                NotAttemptedCount = recordsNotAttempted > 0 ? recordsNotAttempted : null,
                DeferredUpdatesNotAttempted = deferredNotAttempted > 0 ? deferredNotAttempted : null,
                CreatedCount = totalCreated,
                UpdatedCount = totalUpdated,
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
            ConcurrentBag<MigrationError> errors,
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
            bool cleanupDiagnostic = false)
        {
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
                UnresolvedLookupFailures = ex is UnresolvedLookupException unresolved
                    ? unresolved.Errors.Count : deferredResult?.Errors.Count(e => !e.IsUnconfirmed) ?? 0,
                UnresolvedLookupsSkipped = CountUnresolvedLookupsSkipped(warnings),
                Duration = duration,
                EntityResults = entityResults.ToArray(),
                // An observer or error callback failing after a file rejection is not a record failure:
                // the file errors are already in errors and were already reported.
                Errors = streamFailed || observerFailed || ex is OperationCanceledException or ImportFailureException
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
            var reported = ex is ImportFailureException || (stoppedDuringWrites && result.RecordsUnconfirmed > 0)
                ? new ImportFailureException(exceptionError, result.Errors.Count(e => e.IsUnconfirmed))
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
                    reportError(exceptionError);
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

        private async Task ImportEntityAsync(
            EntityImportResult result,
            IReadOnlyList<Entity> records,
            IReadOnlyList<string>? deferredFields,
            IReadOnlyDictionary<string, FieldValidity> fieldMetadata,
            ImportContext context,
            ImportMode effectiveMode,
            IWarningCollector warnings,
            ConcurrentBag<TeamReferenceTally> teamReferences,
            CancellationToken cancellationToken)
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

            // Compute elapsed time for date shifting
            var elapsed = context.Data.ExportedAt != default
                ? DateTime.UtcNow - context.Data.ExportedAt
                : TimeSpan.Zero;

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
            foreach (var record in records)
            {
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
                if (shouldSkip) continue;

                // Step 2: Collect state transitions (before stripping statecode/statuscode)
                // Use first matching handler only — each entity has at most one handler by design.
                var stateHandler = _stateTransitionHandlers.FirstOrDefault(h => h.CanHandle(entityName));
                if (stateHandler != null)
                {
                    var transition = stateHandler.GetTransition(record, context);
                    if (transition != null)
                    {
                        context.StateTransitions.Add(entityName, record.Id, transition);
                    }
                }

                // Step 2b: Generic state transition collection for entities without handlers
                if (stateHandler == null)
                {
                    var sc = record.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0;
                    var stc = record.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1;
                    if (sc != 0)
                    {
                        context.StateTransitions.Add(entityName, record.Id, new StateTransitionData
                        {
                            EntityName = entityName,
                            RecordId = record.Id,
                            StateCode = sc,
                            StatusCode = stc
                        });
                    }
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
                if (elapsed != TimeSpan.Zero && dateFieldModes.Count > 0)
                {
                    foreach (var (fieldName, mode) in dateFieldModes)
                    {
                        if (transformed.Contains(fieldName) && transformed[fieldName] is DateTime dtValue)
                        {
                            var shifted = DateShifter.Shift(dtValue, mode, elapsed);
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

                var prepared = PrepareRecordForImport(
                    transformed, deferredSet, fieldMetadata, idMappings, options, effectiveMode,
                    teamsNotImported, preparedRecords.Count);
                preparedRecords.Add(prepared);
            }

            // Published before the write, so the references are still reported if the write throws.
            if (!teamsNotImported.IsEmpty)
            {
                teamReferences.Add(teamsNotImported);
            }

            // Convert to array for ExecuteWithOwnerGroupingAsync
            var ownerMapping = ownerMappingList?.ToArray();

            // Create progress adapter that bridges BulkOperationExecutor progress to IProgressReporter
            var progressAdapter = ProgressAdapterFactory.Create(progress, snapshot => new ProgressEventArgs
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
            });

            // Pass ALL records to BulkOperationExecutor - it handles batching dynamically
            var bulkOptions = new BulkOperationOptions
            {
                ContinueOnError = options.ContinueOnError,
                BypassCustomLogic = options.BypassCustomPlugins,
                BypassPowerAutomateFlows = options.BypassPowerAutomateFlows
            };

            result.PlannedWrites = preparedRecords.Count;
            BulkOperationResult bulkResult;
            if (options.UseBulkApis)
            {
                // Track if we fell back to individual operations (for warning emission)
                var wasKnownBulkNotSupported = _prober.IsKnownBulkNotSupported(entityName);

                var operationType = effectiveMode switch
                {
                    ImportMode.Create => BulkOperationType.Create,
                    ImportMode.Update => BulkOperationType.Update,
                    _ => BulkOperationType.Upsert
                };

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
                        async (_, recs) => await ExecuteIndividualOperationsAsync(entityName, recs.ToList(), effectiveMode, options, result, null, cancellationToken).ConfigureAwait(false),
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
                        entityName, preparedRecords, ownerMapping, BulkOperationType.Upsert, bulkOptions,
                        effectiveMode, options, result, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // UseBulkApis is false - use individual operations directly
                    bulkResult = await ExecuteIndividualOperationsAsync(entityName, preparedRecords, effectiveMode, options, result, null, cancellationToken).ConfigureAwait(false);
                }
            }

            // Track ID mappings - for bulk operations, IDs are preserved from Entity.Id
            for (var i = 0; i < records.Count; i++)
            {
                var oldId = records[i].Id;
                idMappings.AddMapping(entityName, oldId, oldId);
            }

            // Record which records this write actually reached the target, so a deferred lookup
            // to a record that was filtered out or whose write failed is treated as unresolved.
            context.WrittenRecords?.MarkWritten(entityName, preparedRecords, bulkResult);

            result.RecordCount = bulkResult.TotalCount;
            result.NotAttemptedCount = bulkResult.NotAttemptedCount;
            result.SuccessCount = bulkResult.SuccessCount;
            result.FailureCount = ConfirmedFailures(bulkResult);
            result.CreatedCount = bulkResult.CreatedCount;
            result.UpdatedCount = bulkResult.UpdatedCount;
            if (result.Errors.Count == 0 && bulkResult.Errors.Count > 0)
            {
                result.Errors = WriteErrors(entityName, effectiveMode, bulkResult.Errors);
            }
            result.Success = bulkResult.FailureCount == 0 && bulkResult.SuccessCount == preparedRecords.Count;
        }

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
                var errors = WriteErrors(result.EntityLogicalName, mode, completed.Errors);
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
            string entityName, ImportMode effectiveMode, IReadOnlyList<BulkOperationError> errors)
        {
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

                allErrors.Add(WriteError(entityName, effectiveMode, error, confirmedSiblingIds, evidence));
            }

            return allErrors;
        }

        private static MigrationError WriteError(
            string entityName,
            ImportMode mode,
            BulkOperationError error,
            ISet<Guid>? confirmedSiblingIds = null,
            IReadOnlyList<BatchFailureDiagnostic>? diagnostics = null,
            int? inputIndex = null)
        {
            return new MigrationError
            {
                Phase = MigrationPhase.Importing,
                EntityLogicalName = entityName,
                RecordIndex = inputIndex ?? error.Index,
                IsUnconfirmed = error.IsUnconfirmed,
                RecordId = error.RecordId,
                ErrorCode = error.ErrorCode,
                Operation = mode.ToString(),
                Message = error.Message,
                Diagnostics = diagnostics,
                Pattern = mode == ImportMode.Update
                    ? ImportErrorClassifier.MissingRecordPatternFor(
                        error.ErrorCode, error.Message, entityName, error.RecordId, confirmedSiblingIds,
                        error.SharedUpdateTargetCounts, diagnostics)
                    : null
            };
        }

        private async Task<BulkOperationResult> ExecuteIndividualOperationsAsync(
            string entityName,
            List<Entity> records,
            ImportMode effectiveMode,
            ImportOptions options,
            EntityImportResult result,
            DataverseClientOptions? clientOptions,
            CancellationToken cancellationToken,
            IReadOnlyList<int>? inputIndices = null)
        {
            var createdIds = new List<Guid>();
            var errors = new List<BulkOperationError>();
            var successCount = 0;
            var failureCount = 0;

            var client = await _connectionPool.GetClientAsync(clientOptions, cancellationToken: cancellationToken).ConfigureAwait(false);

            // A throw bypasses the normal entity/group result merge. Keep already-settled errors
            // at their original input positions, without counting successful writes twice.
            void PreserveRowErrors()
            {
                if (errors.Count == 0) return;
                result.FailureCount += errors.Count(error => !error.IsUnconfirmed);
                result.Errors = result.Errors.Concat(errors.Select(error => WriteError(
                    entityName, effectiveMode, error, inputIndex: inputIndices?[error.Index]))).ToArray();
            }

            Exception? primary = null;
            try
            {
                for (var i = 0; i < records.Count; i++)
                {
                    var record = records[i];
                    var dispatched = false;
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        result.RecordCount++;
                        dispatched = true;
                        Guid newId;
                        switch (effectiveMode)
                        {
                            case ImportMode.Create:
                                var createRequest = new CreateRequest { Target = record };
                                createRequest.ApplyBypassOptions(options);
                                var createResponse = (CreateResponse)await client.ExecuteAsync(createRequest, cancellationToken).ConfigureAwait(false);
                                newId = createResponse.id;
                                break;
                            case ImportMode.Update:
                                var updateRequest = new UpdateRequest { Target = record };
                                updateRequest.ApplyBypassOptions(options);
                                await client.ExecuteAsync(updateRequest, cancellationToken).ConfigureAwait(false);
                                newId = record.Id;
                                break;
                            default:
                                var upsertRequest = new UpsertRequest { Target = record };
                                upsertRequest.ApplyBypassOptions(options);
                                var upsertResponse = (UpsertResponse)await client.ExecuteAsync(upsertRequest, cancellationToken).ConfigureAwait(false);
                                newId = upsertResponse.Target?.Id ?? record.Id;
                                break;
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
                    catch (Exception ex)
                    {
                        var detail = (ex as System.ServiceModel.FaultException<OrganizationServiceFault>)?.Detail;
                        var message = string.IsNullOrWhiteSpace(detail?.Message) ? ex.Message : detail.Message;
                        var unconfirmed = WriteTimeout.IsUnconfirmed(ex);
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
                                entityName, effectiveMode, error, inputIndex: inputIndices?[i]));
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
                        throw new ImportFailureException(diagnostic);
                    }

                    // Retain the primary exception (including cancellation) while surfacing cleanup separately.
                    result.Errors = result.Errors.Append(diagnostic).ToArray();
                }
            }

            return new BulkOperationResult
            {
                SuccessCount = successCount,
                FailureCount = failureCount,
                CreatedIds = createdIds,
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
                            entityName, recs.ToList(), effectiveMode, options, result, clientOptions, cancellationToken, indices).ConfigureAwait(false),
                        progress,
                        cancellationToken,
                        partial => PreservePartial(result, effectiveMode, partial, indices)).ConfigureAwait(false);
                }
                else
                {
                    groupResult = await ExecuteIndividualOperationsAsync(
                        entityName, groupRecords, effectiveMode, options, result, clientOptions, cancellationToken, indices).ConfigureAwait(false);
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
                        Diagnostics = error.Diagnostics
                    });
                }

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
                result.CreatedCount = totalCreated;
                result.UpdatedCount = totalUpdated;
                if (groupResult.Errors.Count > 0)
                {
                    var remapped = allErrors.GetRange(allErrors.Count - groupResult.Errors.Count, groupResult.Errors.Count);
                    mappedErrors.AddRange(WriteErrors(entityName, effectiveMode, remapped));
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
                CreatedCount = totalCreated,
                UpdatedCount = totalUpdated
            };
        }

        private Entity PrepareRecordForImport(
            Entity record,
            HashSet<string> deferredFields,
            IReadOnlyDictionary<string, FieldValidity> fieldMetadata,
            IdMappingCollection idMappings,
            ImportOptions options,
            ImportMode effectiveMode,
            TeamReferenceTally teamsNotImported,
            int recordOrdinal)
        {
            var prepared = new Entity(record.LogicalName);
            prepared.Id = record.Id; // Keep original ID for mapping

            // UpsertMultiple requires the primary key as an attribute, not just Entity.Id
            // Entity.Id is ignored during creation; must add as attribute for deterministic IDs
            if (record.Id != Guid.Empty)
            {
                var primaryKeyName = $"{record.LogicalName}id";
                prepared[primaryKeyName] = record.Id;
            }

            foreach (var attr in record.Attributes)
            {
                // Skip deferred fields
                if (deferredFields.Contains(attr.Key))
                {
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
                    var mappedRef = RemapEntityReference(er, idMappings, options);
                    if (IsTeamReference(er.LogicalName))
                    {
                        teamsNotImported.Add(recordOrdinal, attr.Key, er);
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

        private EntityReference? RemapEntityReference(
            EntityReference er,
            IdMappingCollection idMappings,
            ImportOptions options)
        {
            // Only a reference to a user goes through the user mapping. A reference to a team is mapped
            // like a reference to any other record below: never through the user mapping, its default
            // user or the importing user, and its type never changes (#2038).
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
                        throw new InvalidOperationException($"Unresolved identity conflict for source user {er.Id}.");
                    }

                    return new EntityReference(EntityNames.SystemUser, options.AcknowledgedUserId.Value);
                }

                // No explicit mapping found - check for current user fallback
                if (options.UserMappings.UseCurrentUserAsDefault && options.CurrentUserId.HasValue)
                {
                    _logger?.LogDebug("User {UserId} not found in mappings, using current user fallback", er.Id);
                    return new EntityReference(EntityNames.SystemUser, options.CurrentUserId.Value);
                }

                // User mapping exists but no mapping found and no fallback available
                return new EntityReference(er.LogicalName, er.Id);
            }

            // Standard ID mapping for non-user references
            if (idMappings.TryGetNewId(er.LogicalName, er.Id, out var newId))
            {
                return new EntityReference(er.LogicalName, newId);
            }

            // Return original - will be processed in deferred phase if needed
            return new EntityReference(er.LogicalName, er.Id);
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
            foreach (var tally in teamReferences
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

            public void Add(int recordOrdinal, string fieldName, EntityReference team)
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
                entry.Records.Add(recordOrdinal);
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
