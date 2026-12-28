using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Internal;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Gives the written records that are active in the file the status reason they have there. The first write leaves it
    /// out, because Dataverse refuses the whole record when the reason does not belong to the state the record has in the
    /// target. This step reads the state and reason of each record, and updates only the active records whose reason
    /// differs. A record that is not active in the target is left as it is and reported.
    /// </summary>
    /// <remarks>
    /// A refusal costs only the status reason of that record, so the step goes on after one whatever
    /// <see cref="ImportOptions.ContinueOnError"/> says, as the state changes do.
    /// </remarks>
    internal sealed class StatusReasonProcessor : IImportPhaseProcessor
    {
        /// <summary>The most records one query asks for.</summary>
        internal const int IdsPerQuery = 500;

        private readonly IDataverseConnectionPool _connectionPool;
        private readonly BulkOperationProber _prober;
        private readonly ILogger? _logger;

        public StatusReasonProcessor(IDataverseConnectionPool connectionPool, BulkOperationProber prober, ILogger? logger = null)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _prober = prober ?? throw new ArgumentNullException(nameof(prober));
            _logger = logger;
        }

        /// <inheritdoc />
        public string PhaseName => "Status Reasons";

        /// <inheritdoc />
        public async Task<PhaseResult> ProcessAsync(ImportContext context, CancellationToken cancellationToken)
        {
            if (context.ActiveStatusReasons.IsEmpty)
                return PhaseResult.Skipped();

            var stopwatch = Stopwatch.StartNew();
            var counts = new Counts();
            var leftInactive = new List<(string Table, int Active, List<Guid> Records)>();
            try
            {
                foreach (var (table, reasons) in context.ActiveStatusReasons.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    await ProcessTableAsync(table, reasons, context, counts, leftInactive, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                WarnLeftInactive(leftInactive, context);
            }

            _logger?.LogInformation("Status reasons complete: {Right} right or set, {Failed} failed, {Unconfirmed} unconfirmed in {Duration}",
                counts.Right, counts.Failed, counts.Unconfirmed, stopwatch.Elapsed);
            return new PhaseResult
            {
                Success = counts.Errors.Count == 0,
                RecordsProcessed = counts.Right + counts.Failed + counts.Unconfirmed,
                SuccessCount = counts.Right,
                FailureCount = counts.Failed,
                UnconfirmedCount = counts.Unconfirmed,
                Duration = stopwatch.Elapsed,
                Errors = counts.Errors
            };
        }

        private async Task ProcessTableAsync(
            string table, IReadOnlyDictionary<Guid, int> reasons, ImportContext context, Counts counts,
            List<(string Table, int Active, List<Guid> Records)> leftInactive, CancellationToken cancellationToken)
        {
            var rows = new List<Row>(reasons.Count);
            foreach (var (sourceId, reason) in reasons)
            {
                if (context.TryGetWrittenId(table, sourceId, out var targetId))
                    rows.Add(new Row(sourceId, targetId, reason));
            }
            if (rows.Count == 0)
                return;

            context.TrackedProgress.Report(new ProgressEventArgs
            {
                Phase = MigrationPhase.ProcessingStateTransitions,
                Entity = table,
                Message = $"Checking the status reason of {rows.Count:N0} active {table} record(s)..."
            });

            var (found, unread) = await ReadAsync(table, rows, context, cancellationToken).ConfigureAwait(false);

            var tally = context.StatusReasons;
            var inactive = new List<Guid>();
            var different = new List<Row>();
            foreach (var row in rows)
            {
                if (!found.TryGetValue(row.TargetId, out var current))
                {
                    tally.Start();
                    tally.Settle();
                    counts.Fail(tally, NewError(table, row, "was not set, because the record could not be read: " +
                        (unread.TryGetValue(row.TargetId, out var why) ? why : "the target did not return it, with its state.")));
                }
                else if (current.State != 0)
                {
                    tally.Start();
                    tally.Settle();
                    inactive.Add(row.SourceId);
                }
                else if (current.Reason == row.Reason)
                {
                    tally.Start();
                    tally.Settle();
                    counts.Right++;
                }
                else
                {
                    different.Add(row);
                }
            }

            if (inactive.Count > 0)
            {
                leftInactive.Add((table, rows.Count, inactive));
                context.TrackedProgress.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.ProcessingStateTransitions,
                    Entity = table,
                    Message = $"Warning: {table}: {LeftInactive(inactive.Count, rows.Count)}"
                });
            }

            if (different.Count > 0)
                await UpdateAsync(table, different, context, counts, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads the state and status reason of the records. A failed query does not stop the step, unless there is no
        /// sign-in: its records are returned with the reason.
        /// </summary>
        private async Task<(ConcurrentDictionary<Guid, (int State, int Reason)> Found, ConcurrentDictionary<Guid, string> Unread)> ReadAsync(
            string table, List<Row> rows, ImportContext context, CancellationToken cancellationToken)
        {
            var key = TieredImporter.PrimaryKeyOf(context.Data.Schema, table);
            var found = new ConcurrentDictionary<Guid, (int State, int Reason)>();
            var unread = new ConcurrentDictionary<Guid, string>();
            await Parallel.ForEachAsync(
                rows.Select(row => row.TargetId).Distinct().Chunk(IdsPerQuery),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, _connectionPool.GetTotalRecommendedParallelism()),
                    CancellationToken = cancellationToken
                },
                async (ids, ct) =>
                {
                    try
                    {
                        var query = new QueryExpression(table) { ColumnSet = new ColumnSet("statecode", "statuscode") };
                        query.Criteria.AddCondition(key, ConditionOperator.In, ids.Cast<object>().ToArray());

                        // The pool takes a client for each query, and waits when the target is busy.
                        var response = (RetrieveMultipleResponse)await _connectionPool.ExecuteAsync(
                            new RetrieveMultipleRequest { Query = query }, ct).ConfigureAwait(false);
                        foreach (var record in response.EntityCollection.Entities)
                        {
                            if (record.GetAttributeValue<OptionSetValue>("statecode") is { } state
                                && record.GetAttributeValue<OptionSetValue>("statuscode") is { } reason)
                                found[record.Id] = (state.Value, reason.Value);
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !SingleWrite.IsStop(ex))
                    {
                        _logger?.LogWarning(ex, "Could not read the status reason of {Count} {Entity} records", ids.Length, table);
                        var why = ConnectionStringRedactor.RedactExceptionMessage(ex.Message);
                        foreach (var id in ids)
                            unread[id] = why;
                    }
                }).ConfigureAwait(false);
            return (found, unread);
        }

        /// <summary>
        /// Sends the status reason, and nothing else, of active records. With the option to continue, the bulk code sends a
        /// refused batch again one record at a time, so that a refusal is about its own record only.
        /// </summary>
        private async Task UpdateAsync(
            string table, List<Row> rows, ImportContext context, Counts counts, CancellationToken cancellationToken)
        {
            var tally = context.StatusReasons;
            var updates = rows.Select(row => new Entity(table, row.TargetId) { ["statuscode"] = new OptionSetValue(row.Reason) }).ToList();
            ProgressEventArgs Progress(int current) => new()
            {
                Phase = MigrationPhase.ProcessingStateTransitions,
                Entity = table,
                Current = current,
                Total = updates.Count,
                Message = $"Setting status reasons: {table}"
            };

            if (!context.Options.UseBulkApis)
            {
                await UpdateOneByOneAsync(updates).ConfigureAwait(false);
                return;
            }

            // The first call returns the outcome of one record, the probe, and the second that of the others.
            var answered = 0;
            var known = 0;
            var wasCancelled = false;
            var oneByOne = false;
            void Record(BulkOperationResult result)
            {
                foreach (var error in result.Errors)
                {
                    var index = known + error.Index;
                    var row = error.Index >= 0 && index < rows.Count ? rows[index] : (Row?)null;
                    if (error.IsUnconfirmed)
                        counts.Unconfirm(tally, NotConfirmed(table, row));
                    else
                        counts.Fail(tally, NewError(table, row, "was not set: " + ConnectionStringRedactor.RedactExceptionMessage(error.Message),
                            error.ErrorCode, error.RefusedBatch));
                }

                var unconfirmed = result.Errors.Count(error => error.IsUnconfirmed);
                tally.Start(result.SuccessCount + result.Errors.Count);
                tally.Settle(result.SuccessCount + result.Errors.Count - unconfirmed);
                counts.Right += result.SuccessCount;
                wasCancelled |= result.WasCancelled;
                answered += result.SuccessCount + result.Errors.Count + result.NotAttemptedCount;
                known = 1;
            }

            try
            {
                await _prober.ExecuteWithProbeAsync(
                    table,
                    updates,
                    BulkOperationType.Update,
                    new BulkOperationOptions
                    {
                        ContinueOnError = true,
                        BypassCustomLogic = context.Options.BypassCustomPlugins,
                        BypassPowerAutomateFlows = context.Options.BypassPowerAutomateFlows
                    },
                    clientOptions: null,
                    (_, records) =>
                    {
                        oneByOne = true;
                        return UpdateOneByOneAsync(records);
                    },
                    ProgressAdapterFactory.Create(context.TrackedProgress, snapshot => Progress((int)snapshot.Processed)),
                    bulkResultReturned: Record,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!oneByOne)
            {
                // Without the partial result of the executor, nobody knows how far the call got.
                if (ex is not DataverseConnectionException { PartialResult: not null })
                    tally.Start(updates.Count - answered);
                throw;
            }

            if (wasCancelled)
                throw new OperationCanceledException(cancellationToken);
            if (!oneByOne && answered < updates.Count)
            {
                // A short answer proves a count, never which records are missing.
                var missing = updates.Count - answered;
                tally.Start(missing);
                counts.Unconfirm(tally, new MigrationError
                {
                    Phase = MigrationPhase.ProcessingStateTransitions,
                    EntityLogicalName = table,
                    Operation = "Update",
                    IsUnconfirmed = true,
                    Message = $"Dataverse did not answer for the status reason of {missing:N0} of {updates.Count:N0} record(s). Verify the target before retrying."
                }, missing);
            }

            async Task<BulkOperationResult> UpdateOneByOneAsync(IReadOnlyList<Entity> records)
            {
                for (var i = 0; i < records.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var request = new UpdateRequest { Target = records[i] };
                    request.ApplyBypassOptions(context.Options);
                    tally.Start();
                    try
                    {
                        await _connectionPool.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                        tally.Settle();
                        counts.Right++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        if (WriteTransport.IsUnanswered(ex))
                        {
                            counts.Unconfirm(tally, NotConfirmed(table, rows[i]));
                        }
                        else
                        {
                            tally.Settle();
                            counts.Fail(tally, NewError(table, rows[i],
                                "was not set: " + ConnectionStringRedactor.RedactExceptionMessage(ex.Message),
                                (ex as FaultException<OrganizationServiceFault>)?.Detail?.ErrorCode));
                            // Without a sign-in, every later update would fail the same way.
                            if (SingleWrite.IsStop(ex))
                                throw;
                        }
                    }

                    if ((i + 1) % 100 == 0 || i == records.Count - 1)
                        context.TrackedProgress.Report(Progress(i + 1));
                }

                return new BulkOperationResult { SuccessCount = records.Count };
            }
        }

        private static void WarnLeftInactive(List<(string Table, int Active, List<Guid> Records)> leftInactive, ImportContext context)
        {
            // The counts first: the JSON output lists only the first warnings, and says how many it leaves out.
            foreach (var (table, active, records) in leftInactive)
            {
                context.Warnings.AddWarning(new ImportWarning
                {
                    Code = ImportWarningCodes.InactiveInTarget,
                    Entity = table,
                    Message = LeftInactive(records.Count, active),
                    Impact = $"{records.Count:N0} of {active:N0} active record(s) left inactive"
                });
            }

            foreach (var (table, _, records) in leftInactive)
            {
                foreach (var id in records)
                {
                    context.Warnings.AddWarning(new ImportWarning
                    {
                        Code = ImportWarningCodes.InactiveInTarget,
                        Entity = table,
                        Message = $"Record {id} is active in the source but not in the target. Its state and status reason were left as they are.",
                        Impact = "1 record left inactive"
                    });
                }
            }
        }

        private static string LeftInactive(int inactive, int active) =>
            $"{inactive:N0} of {active:N0} record(s) that are active in the source are not active in the target. " +
            "Their state and status reason were left as they are. Each has its own warning in the JSON output and in the error report.";

        private static MigrationError NewError(
            string table, Row? row, string outcome, int? errorCode = null, RefusedBatch? refusedBatch = null) => new()
        {
            Phase = MigrationPhase.ProcessingStateTransitions,
            EntityLogicalName = table,
            RecordId = row?.SourceId,
            ErrorCode = errorCode,
            Operation = "Update",
            RefusedBatch = refusedBatch,
            Message = $"Status reason{(row is { } known ? $" {known.Reason}" : "")} {outcome}"
        };

        private static MigrationError NotConfirmed(string table, Row? row) => new()
        {
            Phase = MigrationPhase.ProcessingStateTransitions,
            EntityLogicalName = table,
            RecordId = row?.SourceId,
            Operation = "Update",
            IsUnconfirmed = true,
            Message = $"Status reason{(row is { } known ? $" {known.Reason}" : "")} was sent without an answer. Verify the target before retrying."
        };

        private readonly record struct Row(Guid SourceId, Guid TargetId, int Reason);

        private sealed class Counts
        {
            /// <summary>Records that have the reason of the file, set now or before.</summary>
            public int Right { get; set; }
            public int Failed { get; private set; }
            public int Unconfirmed { get; private set; }
            public List<MigrationError> Errors { get; } = new();

            // The tally keeps the error too, for an import that stops before this step returns.
            public void Fail(StepTally tally, MigrationError error)
            {
                Failed++;
                Errors.Add(error);
                tally.AddError(error);
            }

            public void Unconfirm(StepTally tally, MigrationError error, int records = 1)
            {
                Unconfirmed += records;
                Errors.Add(error);
                tally.AddError(error);
            }
        }
    }
}
