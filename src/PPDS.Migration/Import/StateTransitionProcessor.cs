using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Processes Phase 3 of the import pipeline: applying state transitions
    /// collected during Phase 1 entity import.
    /// </summary>
    internal class StateTransitionProcessor : IImportPhaseProcessor
    {
        private readonly IDataverseConnectionPool _connectionPool;
        private readonly ILogger<StateTransitionProcessor>? _logger;

        /// <inheritdoc />
        public string PhaseName => "State Transitions";

        /// <summary>
        /// Initializes a new instance of the <see cref="StateTransitionProcessor"/> class.
        /// </summary>
        /// <param name="connectionPool">The connection pool for Dataverse operations.</param>
        /// <param name="logger">Optional logger.</param>
        public StateTransitionProcessor(
            IDataverseConnectionPool connectionPool,
            ILogger<StateTransitionProcessor>? logger = null)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task<PhaseResult> ProcessAsync(
            ImportContext context,
            CancellationToken cancellationToken)
        {
            var transitions = context.StateTransitions;
            if (transitions.Count == 0)
            {
                _logger?.LogInformation("No state transitions to process");
                return PhaseResult.Skipped();
            }

            var stopwatch = Stopwatch.StartNew();
            var successCount = 0;
            var failureCount = 0;
            var errors = new List<MigrationError>();
            var tally = context.StateChanges;
            var entityNames = transitions.GetEntityNames().ToList();
            var totalTransitions = transitions.Count;
            var processed = 0;

            // TrackedProgress forwards to context.Progress; inside the importer it also records, by
            // reference, an exception the caller's reporter throws.
            context.TrackedProgress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.ProcessingStateTransitions,
                Message = $"Processing {totalTransitions} state transitions across {entityNames.Count} entities..."
            });

            foreach (var entityName in entityNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entityTransitions = transitions.GetTransitions(entityName);

                foreach (var transition in entityTransitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    processed++;
                    var started = false;
                    IPooledClient? client = null;

                    try
                    {
                        if (context.WrittenRecords != null && !context.TryGetWrittenId(entityName, transition.RecordId, out _))
                            continue;
                        // Resolve mapped record ID
                        var targetId = transition.RecordId;
                        if (context.IdMappings.TryGetNewId(entityName, transition.RecordId, out var mappedId))
                        {
                            targetId = mappedId;
                        }

                        client = await _connectionPool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

                        // Check if record is already in target state (AC-16)
                        if (await IsAlreadyInTargetStateAsync(client, entityName, targetId, transition, cancellationToken).ConfigureAwait(false))
                        {
                            _logger?.LogDebug("Skipping already-in-target-state {Entity}/{Id}", entityName, targetId);
                            tally.Start();
                            tally.Settle();
                            successCount++; // Count as success - already in desired state
                            continue;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        started = true;
                        tally.Start();
                        if (transition.SdkMessage == null)
                        {
                            // Default path: SetStateRequest (AC-06)
                            var request = new OrganizationRequest("SetState")
                            {
                                ["EntityMoniker"] = new EntityReference(entityName, targetId),
                                ["State"] = new OptionSetValue(transition.StateCode),
                                ["Status"] = new OptionSetValue(transition.StatusCode)
                            };
                            request.ApplyBypassOptions(context.Options);
                            await client.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            // Specialized SDK message (AC-07 through AC-15)
                            var request = new OrganizationRequest(transition.SdkMessage);
                            if (transition.MessageData != null)
                            {
                                foreach (var kvp in transition.MessageData)
                                {
                                    request[kvp.Key] = kvp.Value;
                                }
                            }
                            request.ApplyBypassOptions(context.Options);
                            await client.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                        }

                        tally.Settle();
                        successCount++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (!started)
                            tally.Start();
                        tally.Settle();
                        failureCount++;
                        _logger?.LogWarning(ex, "State transition failed for {Entity}/{Id}", entityName, transition.RecordId);
                        var error = new MigrationError
                        {
                            Phase = MigrationPhase.ProcessingStateTransitions,
                            EntityLogicalName = entityName,
                            RecordId = transition.RecordId,
                            Message = "State change failed: " + ConnectionStringRedactor.RedactExceptionMessage(ex.Message)
                        };
                        errors.Add(error);
                        tally.AddError(error);
                    }
                    finally
                    {
                        if (client != null)
                            await ClientRelease.ReleaseAsync(client, _logger).ConfigureAwait(false);
                    }

                    if (processed % 50 == 0)
                    {
                        context.TrackedProgress.Report(new ProgressEventArgs
                        {
                            Phase = MigrationPhase.ProcessingStateTransitions,
                            Current = processed,
                            Total = totalTransitions,
                            Message = $"State transitions: {processed}/{totalTransitions}"
                        });
                    }
                }
            }

            stopwatch.Stop();
            _logger?.LogInformation("State transitions complete: {Success} succeeded, {Failed} failed in {Duration}",
                successCount, failureCount, stopwatch.Elapsed);

            return new PhaseResult
            {
                Success = failureCount == 0,
                RecordsProcessed = successCount + failureCount,
                SuccessCount = successCount,
                FailureCount = failureCount,
                Duration = stopwatch.Elapsed,
                Errors = errors
            };
        }

        /// <summary>
        /// Checks if a record is already in the desired target state.
        /// </summary>
        /// <param name="client">The Dataverse client.</param>
        /// <param name="entityName">The entity logical name.</param>
        /// <param name="recordId">The record ID to check.</param>
        /// <param name="target">The desired target state transition.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>True if the record already matches the target statecode and statuscode, false otherwise.</returns>
        private static async Task<bool> IsAlreadyInTargetStateAsync(
            IPooledClient client, string entityName, Guid recordId, StateTransitionData target, CancellationToken cancellationToken)
        {
            try
            {
                var request = new RetrieveRequest
                {
                    Target = new EntityReference(entityName, recordId),
                    ColumnSet = new ColumnSet("statecode", "statuscode")
                };
                var response = (RetrieveResponse)await client.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                var stateCode = response.Entity.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0;
                var statusCode = response.Entity.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1;
                return stateCode == target.StateCode && statusCode == target.StatusCode;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false; // If we cannot check, proceed with the transition
            }
        }
    }
}
