using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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

            // Create shared import context for phase processors
            var context = new ImportContext(data, plan, options, idMappings, targetFieldMetadata, progress)
            {
                OutputManager = options.OutputManager,
                Warnings = warnings,
                WrittenRecords = new WrittenRecordSet()
            };

            // Disable plugins on entities with disableplugins=true
            var disabledPluginSteps = await DisablePluginsForImportAsync(
                data, options, progress, cancellationToken).ConfigureAwait(false);

            // Track whether we've re-enabled plugins so the finally-block fallback
            // doesn't double-run after the inline call on the happy/failure paths.
            var pluginsReenabled = false;
            var stoppedDuringWrites = false;

            try
            {
                // Phase 1: Process tiers
                var teamReferences = new ConcurrentBag<TeamReferenceTally>();
                try
                {
                    await ProcessTiersAsync(
                        context, entityResults, errors, warnings, teamReferences, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stoppedDuringWrites = true;
                    // The failure result carries the warning too.
                    ReportUnwrittenTeamReferences(teamReferences, context, warnings);
                    throw;
                }
                var totalImported = entityResults.Sum(result => result.SuccessCount);
                var phase1Duration = stopwatch.Elapsed;

                ReportUnwrittenTeamReferences(teamReferences, context, warnings);

                // Phase 2: Process deferred fields
                context.OutputManager?.LogProgress("Starting deferred fields phase");
                var deferredResult = await _deferredFieldProcessor.ProcessAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                var phase2Duration = deferredResult.Duration;

                // Records that failed because a deferred lookup could not be resolved
                foreach (var error in deferredResult.Errors)
                {
                    errors.Add(error);
                    options.ErrorCallback?.Invoke(error);
                }

                // Phase 2.5: Upload file column data (before state transitions —
                // records must still be mutable; closed/inactive records reject file uploads)
                PhaseResult fileColumnResult;
                if (_fileColumnProcessor != null && data.FileData.Count > 0)
                {
                    context.OutputManager?.LogProgress("Starting file column upload phase");
                    fileColumnResult = await _fileColumnProcessor.ProcessAsync(context, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    fileColumnResult = PhaseResult.Skipped();
                }

                // Phase 3: Process state transitions
                PhaseResult stateTransitionResult;
                if (_stateTransitionProcessor != null)
                {
                    context.OutputManager?.LogProgress("Starting state transitions phase");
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
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _logger?.LogWarning(ex,
                                    "Post-import handler {Handler} failed for entity {Entity}",
                                    handler.GetType().Name, entitySchema.LogicalName);
                            }
                        }
                    }
                }

                // Phase 4: Process M2M relationships
                context.OutputManager?.LogProgress("Starting M2M relationships phase");
                var relationshipResult = await _relationshipProcessor.ProcessAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                var phase4Duration = relationshipResult.Duration;

                stopwatch.Stop();

                _logger?.LogInformation("Import complete: {Records} imported, {Deferred} deferred, {Transitions} transitions, {M2M} relationships, {Files} files in {Duration}",
                    totalImported, deferredResult.SuccessCount, stateTransitionResult.SuccessCount, relationshipResult.SuccessCount, fileColumnResult.SuccessCount, stopwatch.Elapsed);

                // D5: re-enable plugins before building the result so any re-enable
                // warnings (PluginStepReenableException → per-step warnings) are
                // captured in ImportResult.Warnings.
                await EnablePluginsAfterImportAsync(disabledPluginSteps, progress, warnings).ConfigureAwait(false);
                pluginsReenabled = true;

                return BuildImportResult(
                    plan, entityResults, errors, warnings,
                    totalImported, data.TotalRecordCount, CountSkipTableRecords(data), deferredResult, relationshipResult,
                    stopwatch.Elapsed, phase1Duration, phase2Duration, phase4Duration,
                    options, progress);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stopwatch.Stop();
                _logger?.LogError(ex, "Import failed");

                if (ex is UnresolvedLookupException unresolved)
                {
                    foreach (var error in unresolved.Errors)
                    {
                        errors.Add(error);
                        options.ErrorCallback?.Invoke(error);
                    }
                }

                // Same as happy path: re-enable before building the failure result
                // so post-import plugin state is visible in the surfaced warnings.
                await EnablePluginsAfterImportAsync(disabledPluginSteps, progress, warnings).ConfigureAwait(false);
                pluginsReenabled = true;

                return BuildFailureResult(
                    context.TiersStarted, stoppedDuringWrites, entityResults, errors, warnings,
                    data.TotalRecordCount, stopwatch.Elapsed, ex, options, progress);
            }
            finally
            {
                // Fallback: only fires if the try/catch above didn't reach the inline
                // re-enable (e.g. OperationCanceledException). Plugins must not stay
                // silently disabled if import is cancelled mid-flight.
                if (!pluginsReenabled)
                {
                    await EnablePluginsAfterImportAsync(disabledPluginSteps, progress, warnings).ConfigureAwait(false);
                }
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
        /// Re-enables plugins that were disabled during import.
        /// </summary>
        private async Task EnablePluginsAfterImportAsync(
            IReadOnlyList<Guid> disabledPluginSteps,
            IProgressReporter progress,
            IWarningCollector warnings)
        {
            if (disabledPluginSteps.Count == 0 || _pluginStepManager == null)
            {
                return;
            }

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Complete,
                Message = $"Re-enabling {disabledPluginSteps.Count} plugin steps..."
            });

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
            CancellationToken cancellationToken)
        {
            var totalEntities = context.Data.EntityData.Count;
            var overallTotal = context.Data.TotalRecordCount;
            long overallProcessed = 0;

            void PublishResult(EntityImportResult result)
            {
                entityResults.Add(result);
                foreach (var error in result.Errors)
                {
                    errors.Add(error);
                    if (!error.CancelledInFlight)
                    {
                        context.Options.ErrorCallback?.Invoke(error);
                    }
                }
            }

            foreach (var tier in context.Plan.Tiers)
            {
                context.TiersStarted++;
                var tierStopwatch = Stopwatch.StartNew();
                var tierRecordsSuccess = 0L;
                var tierRecordsFailed = 0L;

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
                                // Client release is a run diagnostic without an input row.
                                if (failure.Error.RecordIndex.HasValue && !failure.Error.IsUnconfirmed)
                                    result.FailureCount++;
                                result.Errors = result.Errors.Append(failure.Error).ToArray();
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

                        Interlocked.Add(ref overallProcessed, result.RecordCount);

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

                tierStopwatch.Stop();
                var tierDuration = tierStopwatch.Elapsed;
                var tierRps = tierDuration.TotalSeconds > 0
                    ? tierRecordsSuccess / tierDuration.TotalSeconds
                    : 0;

                var tierSummaryMessage = tierRecordsFailed > 0
                    ? $"Tier {tier.TierNumber} completed: {tier.Entities.Count} entities, {tierRecordsSuccess:N0} records ({tierRecordsFailed:N0} failed) in {tierDuration:mm\\:ss} @ {tierRps:F0} rec/s"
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
            var result = new ImportResult
            {
                Success = errors.IsEmpty && entityResults.All(entity => entity.Success),
                TiersProcessed = plan.TierCount,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = totalImported,
                RecordsUpdated = deferredResult.SuccessCount,
                RelationshipsProcessed = relationshipResult.SuccessCount,
                RelationshipsFailed = relationshipResult.FailureCount,
                UnresolvedLookupFailures = deferredResult.Errors.Count,
                UnresolvedLookupsSkipped = CountUnresolvedLookupsSkipped(warnings),
                Duration = duration,
                Phase1Duration = phase1Duration,
                Phase2Duration = phase2Duration,
                Phase3Duration = phase3Duration,
                EntityResults = entityResults.ToArray(),
                Errors = errors.ToArray(),
                PoolStatistics = _connectionPool.Statistics,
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
                CreatedCount = totalCreated,
                UpdatedCount = totalUpdated,
                M2MCount = relationshipResult.SuccessCount > 0 ? relationshipResult.SuccessCount : null,
                RelationshipsFailed = relationshipResult.FailureCount > 0 ? relationshipResult.FailureCount : null,
                UnresolvedLookupFailures = result.UnresolvedLookupFailures > 0 ? result.UnresolvedLookupFailures : null,
                UnresolvedLookupsSkipped = result.UnresolvedLookupsSkipped > 0 ? result.UnresolvedLookupsSkipped : null,
                SkippedRecordCount = skippedRecordCount > 0 ? skippedRecordCount : null,
                PoolStatistics = _connectionPool.Statistics,
                Duration = result.Duration,
                Errors = errors.ToArray()
            });

            return result;
        }

        /// <summary>
        /// Builds the failure import result when an exception occurs.
        /// </summary>
        private ImportResult BuildFailureResult(
            int tiersStarted,
            bool stoppedDuringWrites,
            ConcurrentBag<EntityImportResult> entityResults,
            ConcurrentBag<MigrationError> errors,
            IWarningCollector warnings,
            int sourceRecordCount,
            TimeSpan duration,
            Exception ex,
            ImportOptions options,
            IProgressReporter progress)
        {
            var safeMessage = ConnectionStringRedactor.RedactExceptionMessage(ex.Message);

            var exceptionError = (ex as ImportFailureException)?.Error ?? new MigrationError
            {
                Phase = MigrationPhase.Importing,
                Message = safeMessage,
                // Classify the stop explicitly: its message names the steps it skipped, and text matching
                // would read "duplicate rule publication" as a duplicate record.
                Pattern = ex is UnresolvedLookupException ? UnresolvedLookupException.ErrorPattern : null
            };

            var unconfirmed = errors.Count(error => error.IsUnconfirmed);
            progress.Error(new ImportFailureException(exceptionError, unconfirmed), "Import failed");
            // Each stopped worker already published its own write error before rethrowing.
            if (ex is not ImportFailureException)
            {
                errors.Add(exceptionError);
                options.ErrorCallback?.Invoke(exceptionError);
            }

            var results = entityResults.ToArray();

            return new ImportResult
            {
                Success = false,
                TiersProcessed = tiersStarted,
                SourceRecordCount = sourceRecordCount,
                RecordsImported = results.Sum(result => result.SuccessCount),
                StoppedWriteFailureCount = stoppedDuringWrites ? results.Sum(result => result.FailureCount) : null,
                UnresolvedLookupFailures = ex is UnresolvedLookupException unresolved ? unresolved.Errors.Count : 0,
                UnresolvedLookupsSkipped = CountUnresolvedLookupsSkipped(warnings),
                Duration = duration,
                EntityResults = results,
                Errors = errors.ToArray(),
                PoolStatistics = _connectionPool.Statistics,
                Warnings = warnings.GetWarnings()
            };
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
            DataverseClientOptions? clientOptions,
            CancellationToken cancellationToken,
            IReadOnlyList<int>? inputIndices = null)
        {
            var client = await _connectionPool.GetClientAsync(clientOptions, cancellationToken: cancellationToken).ConfigureAwait(false);
            BulkOperationResult? completed = null;
            try
            {
                completed = await WriteIndividualRowsAsync(
                    client, entityName, records, effectiveMode, options, result, cancellationToken, inputIndices).ConfigureAwait(false);
                return completed;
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
                        Operation = "ReleaseClient",
                        Message = "Client release failed: " + ConnectionStringRedactor.RedactExceptionMessage(release.Message)
                    };

                    if (completed == null)
                    {
                        // A row failure or cancellation is already unwinding. Keep it as the primary exception.
                        result.Errors = result.Errors.Append(diagnostic).ToArray();
                    }
                    else
                    {
                        // Release interrupted the normal result merge. The loop already counted
                        // confirmed writes, so retain just the row faults at their original indices.
                        result.FailureCount += ConfirmedFailures(completed);
                        result.Errors = result.Errors.Concat(completed.Errors.Select(error => WriteError(
                            entityName, effectiveMode, error, inputIndex: inputIndices?[error.Index]))).ToArray();
                        if (release is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                        throw new ImportFailureException(diagnostic);
                    }
                }
            }
        }

        private static async Task<BulkOperationResult> WriteIndividualRowsAsync(
            IPooledClient client,
            string entityName,
            List<Entity> records,
            ImportMode effectiveMode,
            ImportOptions options,
            EntityImportResult result,
            CancellationToken cancellationToken,
            IReadOnlyList<int>? inputIndices)
        {
            var createdIds = new List<Guid>();
            var errors = new List<BulkOperationError>();
            var successCount = 0;
            var failureCount = 0;

            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                var dispatched = false;
                try
                {
                    OrganizationRequest request = effectiveMode switch
                    {
                        ImportMode.Create => new CreateRequest { Target = record },
                        ImportMode.Update => new UpdateRequest { Target = record },
                        _ => new UpsertRequest { Target = record }
                    };
                    request.ApplyBypassOptions(options);
                    cancellationToken.ThrowIfCancellationRequested();
                    dispatched = true;
                    result.RecordCount++;
                    var response = await client.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                    var newId = effectiveMode switch
                    {
                        ImportMode.Create => ((CreateResponse)response).id,
                        ImportMode.Update => record.Id,
                        _ => ((UpsertResponse)response).Target?.Id ?? record.Id
                    };

                    createdIds.Add(newId);
                    successCount++;
                    result.SuccessCount++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The normal group merge will not run. Preserve outcomes at their input positions.
                    if (errors.Count > 0)
                    {
                        result.FailureCount += errors.Count(error => !error.IsUnconfirmed);
                        result.Errors = result.Errors.Concat(errors.Select(error => WriteError(
                            entityName, effectiveMode, error, inputIndex: inputIndices?[error.Index]))).ToArray();
                    }
                    if (dispatched)
                    {
                        var interrupted = new MigrationError
                        {
                            EntityLogicalName = entityName,
                            Operation = effectiveMode.ToString(),
                            Phase = MigrationPhase.Importing,
                            RecordId = record.Id == Guid.Empty ? null : record.Id,
                            RecordIndex = inputIndices?[i] ?? i,
                            IsUnconfirmed = true,
                            CancelledInFlight = true,
                            Pattern = ImportErrorClassifier.UnconfirmedWrite,
                            Message = "Write outcome unconfirmed. Verify the target before retrying."
                        };
                        result.Errors = result.Errors.Append(interrupted).ToArray();
                    }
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
                            entityName, effectiveMode, error, inputIndex: inputIndices?[i]));
                    }

                    failureCount++;
                    errors.Add(error);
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
                result.SuccessCount = totalSuccess;
                result.FailureCount += ConfirmedFailures(groupResult);
                result.CreatedCount = totalCreated;
                result.UpdatedCount = totalUpdated;
                if (groupResult.Errors.Count > 0)
                {
                    var remapped = allErrors.GetRange(allErrors.Count - groupResult.Errors.Count, groupResult.Errors.Count);
                    mappedErrors.AddRange(WriteErrors(entityName, effectiveMode, remapped));
                }
            }

            return new BulkOperationResult
            {
                SuccessCount = totalSuccess,
                FailureCount = totalFailure,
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
            IWarningCollector warnings)
        {
            foreach (var tally in teamReferences
                .OrderBy(t => t.TierNumber)
                .ThenBy(t => t.EntityName, StringComparer.Ordinal))
            {
                tally.RemoveWrittenTeams(context);
                ReportTeamsNotImported(tally.EntityName, tally, warnings, context.Progress);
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
            IProgressReporter progress)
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

            progress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.Importing,
                Message = $"Warning: {entityName}: {message}"
            });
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
