using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Internal;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Processes deferred fields after the initial entity import.
    /// Deferred fields are self-referential lookups that couldn't be set during initial import
    /// because the target records didn't exist yet.
    /// </summary>
    internal class DeferredFieldProcessor : IImportPhaseProcessor
    {
        private readonly IDataverseConnectionPool _connectionPool;
        private readonly BulkOperationProber _prober;
        private readonly ILogger<DeferredFieldProcessor>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="DeferredFieldProcessor"/> class.
        /// </summary>
        /// <param name="connectionPool">The connection pool.</param>
        /// <param name="prober">The bulk operation prober.</param>
        /// <param name="logger">Optional logger.</param>
        public DeferredFieldProcessor(
            IDataverseConnectionPool connectionPool,
            BulkOperationProber prober,
            ILogger<DeferredFieldProcessor>? logger = null)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _prober = prober ?? throw new ArgumentNullException(nameof(prober));
            _logger = logger;
        }

        private const string NotWrittenReason =
            "the referenced record was not sent, or its write could not be confirmed";
        private const string NotStartedReason =
            "the referenced record was not sent, because the import stopped before its table";

        /// <inheritdoc />
        public string PhaseName => "Deferred Fields";

        /// <inheritdoc />
        public async Task<PhaseResult> ProcessAsync(
            ImportContext context,
            CancellationToken cancellationToken)
        {
            if (context.Plan.DeferredFieldCount == 0)
            {
                _logger?.LogDebug("No deferred fields to process");
                return PhaseResult.Skipped();
            }

            var stopwatch = Stopwatch.StartNew();
            var outcomes = context.DeferredOutcomes ?? new DeferredTally();
            var skipUnresolved = context.Options.SkipUnresolvedLookups;
            var unresolvedErrors = new List<MigrationError>();
            var onlyNotStarted = true; // every unresolved lookup names a row of a table that was never started
            var pending = new List<(string EntityName, string FieldList, List<Entity> Updates, List<Guid> SourceIds, Dictionary<int, List<string>> Importers)>();

            // Pass 1: build every entity's updates and find unresolved lookups before anything is written,
            // so that a run that must stop on an unresolved lookup writes no deferred lookup at all.
            foreach (var (entityName, fields) in context.Plan.DeferredFields)
            {
                if (!context.Data.EntityData.TryGetValue(entityName, out var records))
                {
                    continue;
                }

                var fieldList = string.Join(", ", fields);
                var required = context.Data.Schema.Entities
                    .FirstOrDefault(table => table.LogicalName.Equals(entityName, StringComparison.OrdinalIgnoreCase))?
                    .Fields.Where(field => field.IsRequired).Select(field => field.LogicalName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var updates = new List<Entity>();
                var sourceIds = new List<Guid>();
                var importers = new Dictionary<int, List<string>>(); // by position in updates: the columns that get the importing user
                foreach (var record in records)
                {
                    // A record the entity phase did not write (a filter skipped it or its write failed)
                    // gets no deferred update: it does not exist to be updated. A record whose write
                    // outcome could not be matched to its records may or may not exist, so it gets no
                    // update either, and each deferred lookup it carries is listed as left unset.
                    if (!context.TryGetWrittenId(entityName, record.Id, out var newId))
                    {
                        if (context.WrittenRecords != null && context.WrittenRecords.IsUnknown(entityName, record.Id))
                        {
                            WarnWriteUnknown(context, entityName, record, fields);
                        }

                        continue;
                    }

                    var update = new Entity(entityName, newId);
                    var hasUpdates = false;
                    List<string>? unresolved = null;
                    List<string>? importerFields = null;
                    var requiredMissing = false;
                    var notStarted = true;

                    foreach (var fieldName in fields)
                    {
                        if (WaitingLookup(context, record, fieldName) is { } er)
                        {
                            var how = context.Lookups?.HowToSet(entityName, fieldName) ?? DeferredWrite.Update;
                            if (how == DeferredWrite.CreateOnly)
                            {
                                context.Warnings.AddWarning(new ImportWarning
                                {
                                    Code = ImportWarningCodes.UnresolvedLookupSkipped,
                                    Entity = entityName,
                                    Message = $"Record {record.Id}: lookup {fieldName} -> {er.LogicalName} {er.Id} was left unset: " +
                                              "the target accepts this column only when the record is created, and the record it " +
                                              "names is written later.",
                                    Impact = "1 lookup left unset"
                                });
                            }
                            if (how != DeferredWrite.Update)
                                continue;

                            if (context.TryGetWrittenId(er.LogicalName, er.Id, out var mappedId))
                            {
                                update[fieldName] = new EntityReference(er.LogicalName, mappedId);
                                hasUpdates = true;
                            }
                            else if (context.WrittenRecords?.HasUnconfirmedAttempt(er.LogicalName, er.Id) == false)
                            {
                                // The same rule as the first write: this import did not try to write the record
                                // (a filter left it out), so the lookup is sent and Dataverse decides.
                                update[fieldName] = context.Lookups?.ForUnwritten(er) ?? new EntityReference(er.LogicalName, er.Id);
                                if (context.Lookups?.SendsImporter(er) == true)
                                    (importerFields ??= new List<string>()).Add(fieldName);
                                hasUpdates = true;
                            }
                            else
                            {
                                requiredMissing |= required?.Contains(fieldName) == true;
                                notStarted &= context.WrittenRecords?.IsNotStarted(er.LogicalName, er.Id) == true;
                                (unresolved ??= new List<string>()).Add(
                                    $"{fieldName} -> {er.LogicalName} {er.Id}");
                            }
                        }
                    }

                    if (unresolved != null)
                    {
                        var reason = notStarted ? NotStartedReason : NotWrittenReason;
                        if (skipUnresolved && !requiredMissing)
                        {
                            foreach (var lookup in unresolved)
                            {
                                context.Warnings.AddWarning(new ImportWarning
                                {
                                    Code = ImportWarningCodes.UnresolvedLookupSkipped,
                                    Entity = entityName,
                                    Message = $"Record {record.Id}: lookup {lookup} could not be resolved " +
                                              $"({reason}) and was left unset.",
                                    Impact = "1 lookup left unset"
                                });
                            }
                        }
                        else
                        {
                            var unresolvedError = new MigrationError
                            {
                                Phase = MigrationPhase.ProcessingDeferredFields,
                                EntityLogicalName = entityName,
                                RecordId = record.Id,
                                Message = $"Lookup {string.Join("; ", unresolved)} could not be resolved: " +
                                          $"{reason}. None of the record's " +
                                          $"deferred lookups ({fieldList}) was set; they are not part of the record's " +
                                          "entity-phase write. " +
                                          (notStarted ? "Correct the row that stopped the import, then import again."
                                              : requiredMissing
                                              ? "A required lookup cannot be skipped."
                                              : "To leave unresolved lookups unset instead, enable SkipUnresolvedLookups (--skip-unresolved-lookups).")
                            };
                            unresolvedErrors.Add(unresolvedError);
                            onlyNotStarted &= notStarted;

                            // Recorded once, where it is found, so an import interrupted later in this phase still
                            // reports it. A strict run stops below and reports it through its exception instead.
                            if (context.Options.ContinueOnError)
                            {
                                outcomes.AddUnresolved(unresolvedError);
                            }

                            // The record fails: no deferred update is sent for it.
                            continue;
                        }
                    }

                    if (hasUpdates)
                    {
                        if (importerFields != null)
                            importers[updates.Count] = importerFields;
                        updates.Add(update);
                        sourceIds.Add(record.Id);
                    }
                }

                if (updates.Count == 0)
                {
                    _logger?.LogDebug("No deferred field updates needed for {Entity}", entityName);
                    continue;
                }

                pending.Add((entityName, fieldList, updates, sourceIds, importers));
            }

            if (unresolvedErrors.Count > 0 && !context.Options.ContinueOnError)
            {
                // The import has already stopped writing tables. Rows that wait for a table it did not start are
                // reported, and every other written row still gets its later steps.
                if (!onlyNotStarted)
                    throw new UnresolvedLookupException(unresolvedErrors);

                foreach (var error in unresolvedErrors)
                    outcomes.AddUnresolved(error);
            }

            // Pass 2: write the deferred lookups.
            outcomes.Planned = pending.Sum(item => item.Updates.Count);
            try
            {
                for (var group = 0; group < pending.Count; group++)
                {
                    var (entityName, fieldList, updates, sourceIds, importers) = pending[group];
                    _logger?.LogDebug("Processing {Count} deferred field updates for {Entity} ({Fields})",
                        updates.Count, entityName, fieldList);

                    // Report initial progress
                    context.Progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.ProcessingDeferredFields,
                        Entity = entityName,
                        Field = fieldList,
                        Current = 0,
                        Total = updates.Count,
                        Message = $"Updating deferred fields: {fieldList}"
                    });

                    var result = await ExecuteUpdatesAsync(
                        entityName, updates, sourceIds, fieldList, context, outcomes, cancellationToken).ConfigureAwait(false);

                    var rejected = result.Errors.Where(error => !error.IsUnconfirmed).Select(error => error.Index).ToHashSet();
                    var uncertain = result.Errors.Where(error => error.IsUnconfirmed).Select(error => error.Index).ToHashSet();
                    foreach (var (index, importerFields) in importers)
                    {
                        // Which updates never ran is not known, only their number.
                        if (!rejected.Contains(index))
                            context.UserFallbacks.AddDeferred(entityName, sourceIds[index], importerFields,
                                unconfirmed: uncertain.Contains(index) || result.NotAttemptedCount > 0);
                    }

                    if (result.WasCancelled)
                        throw new OperationCanceledException(cancellationToken);

                    var unconfirmed = result.Errors.Count(error => error.IsUnconfirmed);
                    if (unconfirmed > 0 || result.NotAttemptedCount > 0)
                    {
                        context.Progress.Report(new ProgressEventArgs
                        {
                            Phase = MigrationPhase.ProcessingDeferredFields,
                            Entity = entityName,
                            Message = $"{result.NotAttemptedCount:N0} deferred lookup update(s) not attempted. " +
                                      $"{unconfirmed:N0} unconfirmed. Verify unconfirmed updates before retrying."
                        });
                    }
                    if (!result.IsSuccess && !context.Options.ContinueOnError)
                    {
                        outcomes.AddNotAttempted(pending.Skip(group + 1).Sum(item => item.Updates.Count));
                        break;
                    }
                }
            }
            catch
            {
                outcomes.Stop();
                throw;
            }

            stopwatch.Stop();
            var phase = outcomes.Snapshot(context.Options.ContinueOnError, stopwatch.Elapsed);
            _logger?.LogInformation("Updated {Count} deferred field records ({Unconfirmed} unconfirmed, {NotAttempted} not attempted) in {Duration}ms",
                phase.SuccessCount, phase.UnconfirmedCount, phase.NotAttemptedCount, stopwatch.ElapsedMilliseconds);
            return phase;
        }

        // The value the first write held back, or, when there was no entity phase, the record's own.
        private static EntityReference? WaitingLookup(ImportContext context, Entity record, string field) =>
            context.Lookups != null
                ? context.Lookups.HeldBack(record, field)
                : record.Contains(field) ? record[field] as EntityReference : null;

        // These lookups are listed as warnings, not errors, so a record whose write failed is not counted
        // as failed a second time.
        private static void WarnWriteUnknown(
            ImportContext context, string entityName, Entity record, IReadOnlyList<string> fields)
        {
            foreach (var fieldName in fields)
            {
                if (WaitingLookup(context, record, fieldName) is { } er &&
                    context.Lookups?.HowToSet(entityName, fieldName) is null or DeferredWrite.Update)
                {
                    context.Warnings.AddWarning(new ImportWarning
                    {
                        Code = ImportWarningCodes.UnresolvedLookupSkipped,
                        Entity = entityName,
                        Message = $"Record {record.Id}: lookup {fieldName} -> {er.LogicalName} {er.Id} was left unset: " +
                                  $"the outcome of the {entityName} write could not be matched to its records, so it " +
                                  "is not known whether this record was written. Check the entity-phase errors, then " +
                                  "import again.",
                        Impact = "1 lookup left unset"
                    });
                }
            }
        }

        private async Task<BulkOperationResult> ExecuteUpdatesAsync(
            string entityName,
            List<Entity> updates,
            IReadOnlyList<Guid> sourceIds,
            string fieldList,
            ImportContext context,
            DeferredTally outcomes,
            CancellationToken cancellationToken)
        {
            var bulkOptions = new BulkOperationOptions
            {
                ContinueOnError = context.Options.ContinueOnError,
                BypassCustomLogic = context.Options.BypassCustomPlugins,
                BypassPowerAutomateFlows = context.Options.BypassPowerAutomateFlows
            };

            // Create progress adapter
            var progressAdapter = ProgressAdapterFactory.Create(context.Progress, snapshot => new ProgressEventArgs
            {
                Phase = MigrationPhase.ProcessingDeferredFields,
                Entity = entityName,
                Field = fieldList,
                Current = (int)snapshot.Processed,
                Total = updates.Count,
                SuccessCount = (int)snapshot.Succeeded,
                Message = $"Updating deferred fields: {fieldList}"
            });

            // A bulk call's outcomes are confirmed when it returns. The fallback counts each of its own
            // updates as it settles, and its result is never passed here, so nothing is counted twice.
            var offset = 0;
            var returnedCalls = 0;
            var oneByOne = false;
            void CaptureBulkResult(BulkOperationResult returned)
            {
                returnedCalls++;
                outcomes.AddUpdated(returned.SuccessCount);
                outcomes.AddNotAttempted(returned.NotAttemptedCount);
                var unconfirmed = 0;
                foreach (var error in returned.Errors.Where(error => error.IsUnconfirmed))
                {
                    outcomes.AddUnconfirmed(entityName, sourceIds[offset + error.Index]);
                    unconfirmed++;
                }
                foreach (var error in returned.Errors.Where(error => !error.IsUnconfirmed))
                {
                    // Without a position, the error still says why, but not which record.
                    var index = offset + error.Index;
                    outcomes.AddRejection(entityName,
                        error.Index >= 0 && index < sourceIds.Count ? sourceIds[index] : Guid.Empty,
                        error.ErrorCode, error.Message);
                }
                // The SDK includes uncertain writes in FailureCount for compatibility.
                outcomes.AddRejected(returned.FailureCount - unconfirmed);
                offset = 1; // The second call starts after the single probe record.
            }

            try
            {
                return await _prober.ExecuteWithProbeAsync(
                    entityName,
                    updates,
                    BulkOperationType.Update,
                    bulkOptions,
                    null, // clientOptions
                    (_, recs) =>
                    {
                        oneByOne = true;
                        return ExecuteIndividualUpdatesAsync(
                            entityName, recs.ToList(), sourceIds, fieldList, context, outcomes, cancellationToken);
                    },
                    progressAdapter,
                    bulkResultReturned: CaptureBulkResult,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The probe is the first call. An executor that stops with an exception publishes what it sent, and
                // that is then the second one. Without it, nobody knows how far the call got, unless the exception says it.
                if (!oneByOne && returnedCalls < 2 && ex is not DataverseConnectionException { PartialResult: not null })
                    outcomes.AddUnknown(updates.Count - returnedCalls);
                if (offset == 0 || IsInterruption(context, ex))
                    throw;

                // The probe settled. A later exception is a run diagnostic, not a second row rejection.
                // Preserve all observed batches and let the caller see the original exception.
                outcomes.MarkStop(ex, cleanupDiagnostic: true);
                throw;
            }
        }

        private async Task<BulkOperationResult> ExecuteIndividualUpdatesAsync(
            string entityName,
            List<Entity> updates,
            IReadOnlyList<Guid> sourceIds,
            string fieldList,
            ImportContext context,
            DeferredTally outcomes,
            CancellationToken cancellationToken)
        {
            var successCount = 0;
            var failureCount = 0;
            var notAttempted = 0;
            var errors = new List<BulkOperationError>();

            for (var i = 0; i < updates.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // E5: Acquire a pooled client per update and release it before the next update.
                // CLAUDE.md NEVER: "Hold single pooled client for multiple queries."
                IPooledClient? client = null;
                Exception? rejection = null;
                var unconfirmed = false;
                ExceptionDispatchInfo? interruption = null;
                try
                {
                    var updateRequest = new UpdateRequest { Target = updates[i] };
                    updateRequest.ApplyBypassOptions(context.Options);

                    client = await _connectionPool
                        .GetClientAsync(null, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    await SingleWrite.SendAsync(
                        client, () => client.ExecuteAsync(updateRequest), CancellationToken.None).ConfigureAwait(false);

                    // Confirmed when ExecuteAsync returns, before the client is released, so neither a release
                    // failure nor an interruption loses it, and an interrupted import still reports it.
                    successCount++;
                    outcomes.AddUpdated(1);
                }
                catch (Exception ex)
                {
                    // Acquisition and release faults do not imply that the server received a request.
                    // A report file failure is an IOException too, but says nothing about the connection.
                    if (client != null && ex is not ImportOutputManager.WriteFailure && WriteTransport.IsUnconfirmed(ex))
                    {
                        unconfirmed = true;
                        outcomes.AddUnconfirmed(entityName, sourceIds[i]);
                        errors.Add(new BulkOperationError
                        {
                            Index = i,
                            RecordId = updates[i].Id,
                            ErrorCode = -1,
                            IsUnconfirmed = true,
                            Message = "Deferred update is unconfirmed. Verify the target before retrying."
                        });
                    }

                    // The report failed while the request was out, so its answer is not known either.
                    else if (client != null && IsInterruption(context, ex))
                        outcomes.AddUnknown(1);

                    if (IsInterruption(context, ex))
                        interruption = ExceptionDispatchInfo.Capture(ex);
                    // This update was not sent, and no later one can be. The importer counts them as not attempted.
                    else if (!unconfirmed && SingleWrite.IsStop(ex))
                    {
                        outcomes.MarkStop(ex, cleanupDiagnostic: true);
                        interruption = ExceptionDispatchInfo.Capture(ex);
                    }
                    else if (!unconfirmed)
                        rejection = ex;
                }

                if (client != null)
                {
                    // Released exactly once. A release failure never replaces the row's outcome or an
                    // interruption already caught. An interruption it throws itself stops the phase, and so
                    // does an ordinary one after a confirmed update in a strict run: the update stays counted,
                    // nothing is rejected, and no further client is acquired.
                    try
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (interruption == null && IsInterruption(context, ex))
                    {
                        interruption = ExceptionDispatchInfo.Capture(ex);
                    }
                    catch (Exception ex) when (interruption == null && rejection == null && !unconfirmed &&
                                               !context.Options.ContinueOnError)
                    {
                        // The update was confirmed above; this failure is cleanup, not the row's outcome (#2218).
                        // The phase stops with this same exception. It is marked by reference so the importer keeps
                        // every confirmed update and does not count the stop's error row as a failed record.
                        outcomes.MarkStop(ex, cleanupDiagnostic: true);
                        interruption = ExceptionDispatchInfo.Capture(ex);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug(ex, "Failed to release the client for {Entity} record {RecordId}",
                            entityName, updates[i].Id);
                    }
                }

                if (rejection != null)
                {
                    _logger?.LogDebug(rejection, "Failed to update deferred fields for {Entity} record {RecordId}",
                        entityName, updates[i].Id);
                    failureCount++;
                    outcomes.AddRejected(1);
                    errors.Add(new BulkOperationError
                    {
                        Index = i,
                        RecordId = updates[i].Id != Guid.Empty ? updates[i].Id : null,
                        ErrorCode = -1,
                        Message = ConnectionStringRedactor.RedactExceptionMessage(rejection.Message)
                    });

                    outcomes.AddRejection(entityName, sourceIds[i],
                        (rejection as System.ServiceModel.FaultException<OrganizationServiceFault>)?.Detail?.ErrorCode,
                        rejection.Message);
                    if (!context.Options.ContinueOnError)
                    {
                        // A strict rejection is the primary outcome and stops the phase, once, even when the
                        // release then threw a cancellation or this import's own report failure (#2218). That
                        // secondary interruption is logged, not thrown. The rejection is marked so the importer
                        // keeps the confirmed counts and the row recorded above (#1945). It is still one failed
                        // record, so it is not a cleanup diagnostic.
                        if (interruption != null)
                        {
                            _logger?.LogDebug(interruption.SourceException,
                                "Releasing the client for {Entity} record {RecordId} was interrupted after its update failed",
                                entityName, updates[i].Id);
                        }

                        outcomes.MarkStop(rejection, cleanupDiagnostic: false);
                        ExceptionDispatchInfo.Throw(rejection);
                    }
                }

                // Not a row outcome: the same exception stops the phase (an interruption whatever ContinueOnError
                // says, a strict ordinary release failure as above), and no further client is acquired.
                interruption?.Throw();

                if (unconfirmed && !context.Options.ContinueOnError)
                {
                    notAttempted = updates.Count - i - 1;
                    outcomes.AddNotAttempted(notAttempted);
                    break;
                }

                // Report progress periodically (every 100 records)
                if ((i + 1) % 100 == 0 || i == updates.Count - 1)
                {
                    context.Progress.Report(new ProgressEventArgs
                    {
                        Phase = MigrationPhase.ProcessingDeferredFields,
                        Entity = entityName,
                        Field = fieldList,
                        Current = i + 1,
                        Total = updates.Count,
                        SuccessCount = successCount,
                        FailureCount = failureCount,
                        Message = $"Updating deferred fields: {fieldList}"
                    });
                }
            }

            return new BulkOperationResult
            {
                SuccessCount = successCount,
                FailureCount = errors.Count,
                NotAttemptedCount = notAttempted,
                Errors = errors
            };
        }

        // A cancellation (whatever its token) or this import's own report-write failure, matched by the
        // manager's identity. Neither is an update outcome. Any other failure, including another manager's, is.
        private static bool IsInterruption(ImportContext context, Exception ex) =>
            ex is OperationCanceledException ||
            context.Options.OutputManager?.IdentifyWriteFailure(ex) is not null;
    }
}
