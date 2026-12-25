using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Processes many-to-many relationships after entity import.
    /// Creates associations between records using the mapped IDs.
    /// </summary>
    internal class RelationshipProcessor : IImportPhaseProcessor
    {
        private readonly IDataverseConnectionPool _connectionPool;
        private readonly ILogger<RelationshipProcessor>? _logger;

        /// <summary>
        /// Cache mapping intersect entity names to actual relationship SchemaNames.
        /// Populated lazily on first M2M processing. Key is lowercase intersect entity name.
        /// </summary>
        private ConcurrentDictionary<string, string>? _relationshipNameCache;

        /// <summary>
        /// Tracks whether the metadata cache load failed, for surfacing to callers.
        /// </summary>
        private bool _metadataCacheLoadFailed;

        /// <summary>
        /// Tracks the last reported progress count for throttling.
        /// Thread-safe via Interlocked operations.
        /// </summary>
        private int _lastReportedProgress;

        /// <summary>
        /// The minimum interval between progress reports (in associations).
        /// Default is 500 to reduce log verbosity for high-volume M2M operations.
        /// </summary>
        private const int ProgressReportInterval = 500;

        /// <summary>
        /// Initializes a new instance of the <see cref="RelationshipProcessor"/> class.
        /// </summary>
        /// <param name="connectionPool">The connection pool.</param>
        /// <param name="logger">Optional logger.</param>
        public RelationshipProcessor(
            IDataverseConnectionPool connectionPool,
            ILogger<RelationshipProcessor>? logger = null)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _logger = logger;
        }

        /// <inheritdoc />
        public string PhaseName => "Relationships";

        /// <inheritdoc />
        public async Task<PhaseResult> ProcessAsync(
            ImportContext context,
            CancellationToken cancellationToken)
        {
            if (context.Data.RelationshipData.Count == 0)
            {
                _logger?.LogDebug("No relationships to process");
                return PhaseResult.Skipped();
            }

            var stopwatch = Stopwatch.StartNew();

            // Reset progress throttle state for this run
            _lastReportedProgress = 0;

            // Flatten all M2M operations into a list for parallel processing
            var allOperations = context.Data.RelationshipData
                .SelectMany(kvp => kvp.Value.Select(m2m => (EntityName: kvp.Key, Data: m2m)))
                .ToList();

            // Calculate total target associations for progress reporting
            var totalTargetAssociations = allOperations.Sum(op => op.Data.TargetIds.Count);

            // Pre-load relationship metadata cache before parallel processing
            // This ensures thread-safe access during parallel operations
            await LoadRelationshipMetadataCacheAsync(cancellationToken).ConfigureAwait(false);

            // Thread-safe counters for progress tracking
            var processedAssociations = 0;
            var successCount = 0;
            var failureCount = 0;
            var skippedDuplicateCount = 0;
            var unverifiedLinks = 0;
            var expectedSkips = 0;

            // Get parallelism from connection pool
            var parallelism = _connectionPool.GetTotalRecommendedParallelism();
            _logger?.LogDebug("Processing {Count} M2M operations with parallelism {DOP}",
                allOperations.Count, parallelism);

            // Track all exceptions for non-ContinueOnError mode
            var exceptions = new ConcurrentBag<Exception>();
            var outcomes = context.RelationshipOutcomes ?? new RelationshipTally();
            var shouldStop = false;

            // The first tracked reporting interruption of this run, captured where the tick throws it (#2218).
            var interruption = new ReportingInterruption();

            try
            {
            await Parallel.ForEachAsync(
                allOperations,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken
                },
                async (operation, ct) =>
                {
                    // Check if we should stop (non-ContinueOnError mode hit an error)
                    if (shouldStop)
                    {
                        return;
                    }

                    var (entityName, m2mData) = operation;

                    var skippedTable = context.Data.Schema.GetEntity(entityName)?.ImportMode == ImportMode.Skip;
                    var filtered = context.WrittenRecords?.IsFiltered(entityName, m2mData.SourceId) == true &&
                        !context.WrittenRecords.WasAttempted(entityName, m2mData.SourceId);
                    var written = context.TryGetWrittenId(entityName, m2mData.SourceId, out var sourceNewId)
                        && !skippedTable && !filtered;
                    var mappedTargetIds = new List<Guid>();
                    foreach (var targetId in m2mData.TargetIds)
                    {
                        if (written && context.TryGetWrittenId(m2mData.TargetEntityName, targetId, out var mappedId))
                        {
                            mappedTargetIds.Add(mappedId);
                            continue;
                        }

                        var externalRole = written && m2mData.TargetEntityName.Equals("role", StringComparison.OrdinalIgnoreCase)
                            && context.WrittenRecords?.WasAttempted(m2mData.TargetEntityName, targetId) != true;
                        var code = ImportWarningCodes.ReferencesNotSent;
                        var reason = written ? "target identity was not confirmed" : "source write was not confirmed";
                        if (externalRole)
                        {
                            code = ImportWarningCodes.RoleMappingSkipped;
                            try
                            {
                                if (await RoleExistsAsync(targetId, ct).ConfigureAwait(false))
                                {
                                    mappedTargetIds.Add(targetId);
                                    continue;
                                }
                                reason = "role was not found";
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                _logger?.LogWarning(ex, "Could not read role {RoleId}", targetId);
                                reason = $"role lookup failed: {ex.Message}";
                            }
                        }

                        if (skippedTable || filtered)
                        {
                            code = ImportWarningCodes.SourceSkipped;
                            reason = skippedTable ? "source table was skipped" : "source row was filtered";
                            Interlocked.Increment(ref expectedSkips);
                        }
                        else
                        {
                            Interlocked.Increment(ref unverifiedLinks);
                        }
                        if (written)
                        {
                            context.Links.Start();
                            context.Links.Settle();
                        }
                        Interlocked.Increment(ref processedAssociations);
                        context.Warnings.AddWarning(new ImportWarning
                        {
                            Code = code,
                            Entity = entityName,
                            Message = $"{m2mData.RelationshipName}: {entityName}:{m2mData.SourceId} to " +
                                $"{m2mData.TargetEntityName}:{targetId} skipped because the {reason}.",
                            Impact = "1 association skipped"
                        });
                    }

                    if (mappedTargetIds.Count == 0)
                    {
                        return;
                    }

                    // Resolve relationship name (cache is already loaded and thread-safe)
                    var resolvedRelationshipName = await ResolveRelationshipNameAsync(m2mData.RelationshipName, ct).ConfigureAwait(false);

                    // Get client from pool - each parallel operation gets its own client
                    await using var client = await _connectionPool.GetClientAsync(null, cancellationToken: ct).ConfigureAwait(false);

                    var requests = new Queue<IReadOnlyList<Guid>>();
                    requests.Enqueue(mappedTargetIds);
                    while (requests.TryDequeue(out var targetIds))
                    {
                        if (shouldStop)
                            return;
                        ct.ThrowIfCancellationRequested();

                        var relatedEntities = new EntityReferenceCollection();
                        foreach (var targetId in targetIds)
                        {
                            relatedEntities.Add(new EntityReference(m2mData.TargetEntityName, targetId));
                        }

                        var request = new AssociateRequest
                        {
                            Target = new EntityReference(entityName, sourceNewId),
                            RelatedEntities = relatedEntities,
                            Relationship = new Relationship(resolvedRelationshipName)
                        };
                        // A link between two rows of one table must say which end the target is. The source of an
                        // exported link is the row in the link table's "one" column (ParallelExporter), and this
                        // assumes that Referenced stands for that column. ServiceClient sends the same role for its
                        // reflexive associations. The assumption has not been checked against Dataverse: if it is
                        // wrong, links arrive with their two ends swapped.
                        if (string.Equals(entityName, m2mData.TargetEntityName, StringComparison.OrdinalIgnoreCase))
                            request.Relationship.PrimaryEntityRole = EntityRole.Referenced;
                        request.ApplyBypassOptions(context.Options);

                        context.Links.Start(targetIds.Count);
                        try
                        {
                            await client.ExecuteAsync(request).ConfigureAwait(false);
                        }
                        // One link that already exists rejects the whole request, so its other links were not made.
                        // Send each link on its own to find out which ones exist.
                        catch (Exception ex) when (targetIds.Count > 1 && IsDuplicateAssociationError(ex))
                        {
                            context.Links.Start(-targetIds.Count);
                            foreach (var targetId in targetIds)
                                requests.Enqueue(new[] { targetId });
                            continue;
                        }
                        // The desired state (the association exists) is already achieved.
                        catch (Exception ex) when (IsDuplicateAssociationError(ex))
                        {
                            _logger?.LogDebug("Association already exists for {Source} via {Relationship} - treating as success",
                                sourceNewId, m2mData.RelationshipName);
                            Interlocked.Increment(ref skippedDuplicateCount);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogDebug(ex, "Failed to associate {Source} with {TargetCount} targets via {Relationship}",
                                sourceNewId, targetIds.Count, m2mData.RelationshipName);
                            Interlocked.Add(ref failureCount, targetIds.Count);
                            context.Links.Settle(targetIds.Count);
                            outcomes.AddFailed(DescribeFailure(entityName, m2mData, targetIds, ex), targetIds.Count);

                            if (!context.Options.ContinueOnError)
                            {
                                shouldStop = true;
                                exceptions.Add(ex);
                                return;
                            }
                            continue;
                        }

                        // Settled before the notice, so an interrupted import still reports it, and a failing notice
                        // can no longer change it.
                        context.Links.Settle(targetIds.Count);
                        var newSuccess = Interlocked.Add(ref successCount, targetIds.Count);
                        outcomes.AddSucceeded(targetIds.Count);
                        var current = Interlocked.Add(ref processedAssociations, targetIds.Count);

                        // Report progress (throttled to reduce log verbosity)
                        if (!ShouldReportProgress(current, totalTargetAssociations))
                            continue;
                        try
                        {
                            ReportAssociationProgress(context, new ProgressEventArgs
                            {
                                Phase = MigrationPhase.ProcessingRelationships,
                                Entity = entityName,
                                Relationship = resolvedRelationshipName,
                                Current = current,
                                Total = totalTargetAssociations,
                                SuccessCount = newSuccess,
                                Message = $"[M2M] {resolvedRelationshipName}"
                            }, interruption, cancellationToken);
                        }
                        // This import's own report-write failure and a cancellation the observer threw always escape.
                        // Any other observer failure is not an association outcome: the target accepted the link.
                        catch (Exception ex) when (!IsNotificationFailure(context, ex))
                        {
                            _logger?.LogWarning(ex, "Could not report association progress");
                            if (!context.Options.ContinueOnError)
                            {
                                shouldStop = true;
                                exceptions.Add(ex);
                                return;
                            }
                        }
                    }
                }).ConfigureAwait(false);
            }
            // The interruption escaped its worker, so the loop failed. Once every worker has drained, the loop
            // may surface something else instead: the client release that ran while the interruption unwound
            // (await using), a sibling's ordinary release or acquisition fault recorded first, or a caller
            // cancellation requested later (the loop then discards every recorded exception). The same exception
            // object is restored, so the importer handles it exactly as if it had surfaced alone (#2218).
            catch (Exception drained) when (interruption.First is { } first &&
                                            !ReferenceEquals(drained, first.SourceException))
            {
                _logger?.LogDebug(drained, "M2M association phase stopped by a reporting interruption; this failure is logged, not surfaced");
                first.Throw();
            }

            // If we stopped due to errors in non-ContinueOnError mode, rethrow all
            if (!exceptions.IsEmpty)
            {
                var allExceptions = exceptions.ToArray();
                var stop = allExceptions.Length == 1
                    ? allExceptions[0]
                    : new AggregateException("Multiple M2M association failures", allExceptions);
                // The rows are recorded above.
                if (outcomes.Failed > 0)
                    context.RejectionStop = stop;
                throw stop;
            }

            // Report final completion (parallel counting may not hit exact total)
            if (totalTargetAssociations > 0)
            {
                context.TrackedProgress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.ProcessingRelationships,
                    Entity = "M2M",
                    Relationship = "All relationships",
                    Current = successCount + failureCount + unverifiedLinks + expectedSkips,
                    Total = totalTargetAssociations,
                    SuccessCount = successCount,
                    FailureCount = failureCount,
                    Message = "[M2M] Completed"
                });
            }

            stopwatch.Stop();

            if (skippedDuplicateCount > 0)
            {
                _logger?.LogInformation("Processed {Count} M2M associations in {Duration}ms (parallelism: {DOP}, {Skipped} already existed)",
                    successCount, stopwatch.ElapsedMilliseconds, parallelism, skippedDuplicateCount);
            }
            else
            {
                _logger?.LogInformation("Processed {Count} M2M associations in {Duration}ms (parallelism: {DOP})",
                    successCount, stopwatch.ElapsedMilliseconds, parallelism);
            }

            if (_metadataCacheLoadFailed)
            {
                _logger?.LogError("M2M relationship metadata cache failed to load — relationship name resolution may have used unresolved names");
            }

            return new PhaseResult
            {
                Success = failureCount == 0 && unverifiedLinks == 0 && !_metadataCacheLoadFailed,
                NotAttemptedCount = unverifiedLinks + expectedSkips,
                RecordsProcessed = successCount + failureCount,
                SuccessCount = successCount,
                FailureCount = failureCount,
                Duration = stopwatch.Elapsed,
                Errors = outcomes.Errors
            };
        }

        // One request can carry many links. Name the first few so the row stays readable.
        private static MigrationError DescribeFailure(
            string entityName, ManyToManyRelationshipData link, IReadOnlyList<Guid> targetIds, Exception ex)
        {
            const int maxIdsShown = 5;
            var ids = string.Join(", ", targetIds.Take(maxIdsShown));
            var more = targetIds.Count > maxIdsShown ? $" and {targetIds.Count - maxIdsShown} more" : "";
            return new MigrationError
            {
                Phase = MigrationPhase.ProcessingRelationships,
                EntityLogicalName = entityName,
                RecordId = link.SourceId,
                ErrorCode = (ex as System.ServiceModel.FaultException<OrganizationServiceFault>)?.Detail?.ErrorCode,
                Message = $"Link request for {link.RelationshipName} to {link.TargetEntityName} {ids}{more} failed: " +
                    ConnectionStringRedactor.RedactExceptionMessage(ex.Message)
            };
        }

        /// <summary>
        /// Reports a throttled association tick. Before any file rejection is settled, or without the
        /// importer's tracker, this is a plain report and a failure keeps its existing handling, except
        /// for this import's own report-write failure and a cancellation (see <see cref="IsNotificationFailure"/>).
        /// </summary>
        /// <remarks>
        /// Once this import has settled a rejected file, a failure thrown by the progress observer for the
        /// tick is dropped: it is neither an association failure nor (through the duplicate-key text check)
        /// an association success, and it does not stop the phase. Cancellation is not dropped, and neither
        /// is this import's own report-write failure (<see cref="ImportOutputManager.IdentifyWriteFailure"/>,
        /// matched by the manager's identity): it stops the import, which reports the incomplete report.
        /// Anything the observer did not throw keeps its existing handling. The tick goes through the
        /// internal <see cref="ImportContext.TrackedProgress"/>, which records the observer's exception by
        /// reference.
        /// <para>
        /// A reporting interruption the tick lets through (see <see cref="ReportingInterruption"/>) is also captured
        /// in an exception filter, before the worker's client scope unwinds, unless the caller's
        /// <paramref name="cancellationToken"/> was already cancelled when the tick started: an earlier caller
        /// cancellation keeps its precedence. Nothing is caught or wrapped here.
        /// </para>
        /// </remarks>
        private static void ReportAssociationProgress(
            ImportContext context, ProgressEventArgs args, ReportingInterruption interruption,
            CancellationToken cancellationToken)
        {
            // Read before the tick, so a cancellation requested by the observer itself is not an earlier one.
            var cancelledBefore = cancellationToken.IsCancellationRequested;
            try
            {
                context.TrackedProgress.Report(args);
            }
            catch (Exception ex) when (!cancelledBefore && interruption.Capture(context, ex))
            {
                // Unreachable: Capture always returns false, so the exception is never caught here.
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException &&
                                       !IsOwnReportFailure(context, ex) &&
                                       context.ObserverFailures?.IsSettledProgressFailure(ex) == true)
            {
                // The rejection is already recorded and reported; only this progress tick is lost.
            }
        }

        // This import's own report-write failure, by the manager's identity, not by type or message.
        private static bool IsOwnReportFailure(ImportContext context, Exception ex) =>
            context.Options.OutputManager?.IdentifyWriteFailure(ex) is not null;

        /// <summary>
        /// True when <paramref name="ex"/> stopped a notification about an association outcome that is already
        /// counted, so it must not be counted again as a failed (or, by its text, an existing) association.
        /// </summary>
        /// <remarks>
        /// This import's own report-write failure and a cancellation thrown by the progress observer qualify
        /// with or without a file rejection. Any other progress observer failure qualifies only after a settled
        /// file rejection; before one, it keeps its existing handling. Anything an observer did not throw
        /// (an association failure, including a cancellation from the request) never qualifies.
        /// </remarks>
        private static bool IsNotificationFailure(ImportContext context, Exception ex)
        {
            if (IsOwnReportFailure(context, ex))
                return true;
            if (context.ObserverFailures is not { } observers)
                return false;
            return (ex is OperationCanceledException && observers.SourceOf(ex) == ObserverSource.Progress)
                || observers.IsSettledProgressFailure(ex);
        }

        /// <summary>
        /// The first tracked reporting interruption thrown by an association tick in one
        /// <see cref="ProcessAsync"/> run: this import's own report-write failure (either stream, matched by the
        /// manager's identity) or a cancellation the progress observer threw (matched by reference through
        /// <see cref="ImportContext.ObserverFailures"/>). A cancellation raised anywhere else, such as one a
        /// sibling worker induced, is never captured. Set once, by compare-exchange. Thread-safe.
        /// </summary>
        private sealed class ReportingInterruption
        {
            private ExceptionDispatchInfo? _first;

            internal ExceptionDispatchInfo? First => Volatile.Read(ref _first);

            // Runs in an exception filter, before any scope unwinds. Always returns false.
            internal bool Capture(ImportContext context, Exception ex)
            {
                if (Volatile.Read(ref _first) == null &&
                    (IsOwnReportFailure(context, ex) ||
                     (ex is OperationCanceledException &&
                      context.ObserverFailures?.SourceOf(ex) == ObserverSource.Progress)))
                {
                    Interlocked.CompareExchange(ref _first, ExceptionDispatchInfo.Capture(ex), null);
                }
                return false;
            }
        }

        private async Task<bool> RoleExistsAsync(Guid id, CancellationToken cancellationToken)
        {
            await using var client = await _connectionPool.GetClientAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false);
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("role") { TopCount = 1 };
            query.Criteria.AddCondition("roleid", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, id);
            var roles = await client.RetrieveMultipleAsync(query, cancellationToken).ConfigureAwait(false);
            return roles.Entities.Count > 0;
        }

        /// <summary>
        /// Resolves the actual relationship SchemaName from what may be an intersect entity name.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Some schema files (e.g., CMT-generated or older PPDS schemas) may store the intersect
        /// entity name (e.g., "teamroles") instead of the relationship SchemaName (e.g., "teamroles_association").
        /// This method resolves the correct name by querying Dataverse metadata.
        /// </para>
        /// <para>
        /// Resolution order:
        /// 1. If already cached, return cached value
        /// 2. If cache doesn't have it, try loading all M2M relationships from metadata
        /// 3. Look up by intersect entity name
        /// 4. If still not found, return original name (let Dataverse fail if invalid)
        /// </para>
        /// </remarks>
        private async Task<string> ResolveRelationshipNameAsync(
            string relationshipName,
            CancellationToken cancellationToken)
        {
            var key = relationshipName.ToLowerInvariant();

            // If cache not loaded, load it now
            if (_relationshipNameCache == null)
            {
                await LoadRelationshipMetadataCacheAsync(cancellationToken).ConfigureAwait(false);
            }

            // Check if this is an intersect entity name that maps to a different SchemaName
            if (_relationshipNameCache!.TryGetValue(key, out var resolvedName))
            {
                if (!resolvedName.Equals(relationshipName, StringComparison.OrdinalIgnoreCase))
                {
                    _logger?.LogDebug("Resolved relationship name '{Original}' to '{Resolved}' (intersect entity to SchemaName)",
                        relationshipName, resolvedName);
                }
                return resolvedName;
            }

            // Not found in cache - return original and let Dataverse validate
            return relationshipName;
        }

        /// <summary>
        /// Loads all M2M relationship metadata from Dataverse and builds the intersect entity → SchemaName cache.
        /// </summary>
        private async Task LoadRelationshipMetadataCacheAsync(CancellationToken cancellationToken)
        {
            _relationshipNameCache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                await using var client = await _connectionPool.GetClientAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false);

                var request = new RetrieveAllEntitiesRequest
                {
                    EntityFilters = EntityFilters.Relationships,
                    RetrieveAsIfPublished = false
                };

                var response = (RetrieveAllEntitiesResponse)await client.ExecuteAsync(request).ConfigureAwait(false);

                foreach (var entityMetadata in response.EntityMetadata)
                {
                    if (entityMetadata.ManyToManyRelationships == null)
                        continue;

                    foreach (var rel in entityMetadata.ManyToManyRelationships)
                    {
                        if (string.IsNullOrEmpty(rel.IntersectEntityName) || string.IsNullOrEmpty(rel.SchemaName))
                            continue;

                        // Map both the intersect entity name and the SchemaName to the SchemaName
                        // This handles both cases: when input is the intersect entity or already the SchemaName
                        _relationshipNameCache.TryAdd(rel.IntersectEntityName.ToLowerInvariant(), rel.SchemaName);
                        _relationshipNameCache.TryAdd(rel.SchemaName.ToLowerInvariant(), rel.SchemaName);
                    }
                }

                _logger?.LogDebug("Loaded {Count} M2M relationship mappings from metadata", _relationshipNameCache.Count);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to load M2M relationship metadata - relationship name resolution may fail");
                _metadataCacheLoadFailed = true;
            }
        }

        /// <summary>
        /// Determines if an exception indicates a duplicate association (association already exists).
        /// </summary>
        /// <remarks>
        /// Dataverse throws "Cannot insert duplicate key" (error code 0x80040237) when attempting
        /// to create an association that already exists. This is treated as idempotent success
        /// since the desired state (association exists) is achieved. Only the code decides: a plug-in can refuse a
        /// link with a message that contains the same words.
        /// </remarks>
        private static bool IsDuplicateAssociationError(Exception ex) =>
            ex is System.ServiceModel.FaultException<OrganizationServiceFault> fault
            && fault.Detail?.ErrorCode == ImportErrorClassifier.DuplicateKeyCode;

        /// <summary>
        /// Determines if a progress report should be sent based on throttling rules.
        /// Thread-safe for parallel execution using atomic compare-exchange.
        /// </summary>
        /// <param name="current">Current progress count.</param>
        /// <param name="total">Total count.</param>
        /// <returns>True if progress should be reported.</returns>
        private bool ShouldReportProgress(int current, int total)
        {
            // Always report completion
            if (current == total)
            {
                return true;
            }

            // Throttle intermediate progress using atomic compare-exchange
            var lastReported = _lastReportedProgress;
            if (current - lastReported >= ProgressReportInterval)
            {
                // Attempt atomic update - if another thread updated first, skip this report
                if (Interlocked.CompareExchange(ref _lastReportedProgress, current, lastReported) == lastReported)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
