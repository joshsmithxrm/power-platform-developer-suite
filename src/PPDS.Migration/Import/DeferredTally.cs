using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using PPDS.Dataverse.Security;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Per-import deferred outcomes. Bulk calls contribute as they return. Individual updates contribute
    /// before client release. The same snapshot serves both successful and interrupted phases. An unanswered
    /// dispatch stays separate from rejected rows and known unexecuted rows.
    /// </summary>
    internal sealed class DeferredTally
    {
        private readonly ConcurrentQueue<MigrationError> _errors = new();
        private int _notAttempted;
        private int _updated;
        private int _rejected;
        private int _unresolved;
        private int _planned = -1;
        private int _unknown;
        private StopMark? _stop;

        /// <summary>Records whose deferred update was confirmed.</summary>
        internal int Updated => Volatile.Read(ref _updated);

        internal void AddUpdated(int records)
        {
            if (records > 0)
                Interlocked.Add(ref _updated, records);
        }

        internal void AddRejected(int records)
        {
            if (records > 0)
                Interlocked.Add(ref _rejected, records);
        }

        internal void AddUnresolved(MigrationError error)
        {
            _errors.Enqueue(error);
            Interlocked.Increment(ref _unresolved);
        }

        /// <summary>Lists why Dataverse refused an update. The record itself is counted by <see cref="AddRejected"/>.</summary>
        internal void AddRejection(string entityName, Guid sourceId, int? errorCode, string message) =>
            _errors.Enqueue(new MigrationError
            {
                EntityLogicalName = entityName,
                Phase = MigrationPhase.ProcessingDeferredFields,
                RecordId = sourceId == Guid.Empty ? null : sourceId,
                ErrorCode = errorCode,
                Operation = "Update",
                Message = "Deferred lookup update failed: " + ConnectionStringRedactor.RedactExceptionMessage(message)
            });

        internal void AddNotAttempted(int records)
        {
            if (records > 0)
                Interlocked.Add(ref _notAttempted, records);
        }

        /// <summary>The updates to send, once they are known. Null while the phase still works them out.</summary>
        internal int? Planned
        {
            get => Volatile.Read(ref _planned) is var planned and >= 0 ? planned : null;
            set => Volatile.Write(ref _planned, value ?? -1);
        }

        /// <summary>Counts updates of a bulk call that threw without saying what it had sent.</summary>
        internal void AddUnknown(int records) => Interlocked.Add(ref _unknown, records);

        /// <summary>The phase stopped by an exception: every planned update without an outcome was not attempted.</summary>
        internal void Stop() => Volatile.Write(ref _notAttempted, Math.Max(0,
            (Planned ?? 0) - Updated - Volatile.Read(ref _rejected) - Volatile.Read(ref _unknown) - _errors.Count(error => error.IsUnconfirmed)));

        // The retry manifest uses source IDs. A deferred target may have a remapped ID.
        internal void AddUnconfirmed(string entityName, Guid sourceId) => _errors.Enqueue(new MigrationError
        {
            EntityLogicalName = entityName,
            Phase = MigrationPhase.ProcessingDeferredFields,
            RecordId = sourceId == Guid.Empty ? null : sourceId,
            Operation = "Update",
            IsUnconfirmed = true,
            Message = "Deferred update was submitted without confirmation. Verify the target before retrying."
        });

        /// <summary>
        /// Marks, by reference, the exception a strict run's deferred phase is about to stop with, so the importer
        /// keeps the confirmed counts for it (#2218). A release failure after a confirmed update and a
        /// bulk interruption after a settled probe are run diagnostics. A rejection is still a failed record, and
        /// is already listed (#1945). The exception is never matched by type or message.
        /// </summary>
        internal void MarkStop(Exception stop, bool cleanupDiagnostic)
        {
            if (stop == null) throw new ArgumentNullException(nameof(stop));
            Volatile.Write(ref _stop, new StopMark(stop, cleanupDiagnostic));
        }

        /// <summary>Whether <paramref name="exception"/> is the very exception passed to <see cref="MarkStop"/>.</summary>
        internal bool IsMarkedStop(Exception exception) =>
            exception != null && Volatile.Read(ref _stop) is { } mark && ReferenceEquals(mark.Exception, exception);

        /// <summary>
        /// Whether <paramref name="exception"/> is a marked run diagnostic rather than a failed record.
        /// </summary>
        internal bool IsCleanupStop(Exception exception) =>
            exception != null && Volatile.Read(ref _stop) is { CleanupDiagnostic: true } mark &&
            ReferenceEquals(mark.Exception, exception);

        internal PhaseResult Snapshot(bool continueOnError = false, TimeSpan duration = default)
        {
            var updated = Updated;
            var errors = _errors.ToArray();
            var unconfirmed = errors.Count(error => error.IsUnconfirmed) + Volatile.Read(ref _unknown);
            var unresolved = Volatile.Read(ref _unresolved);
            var failures = Volatile.Read(ref _rejected) + unresolved;
            var notAttempted = Volatile.Read(ref _notAttempted);
            return new PhaseResult
            {
                Success = (failures == 0 || continueOnError) && unconfirmed == 0 && notAttempted == 0,
                RecordsProcessed = updated + failures + unconfirmed,
                SuccessCount = updated,
                FailureCount = failures,
                UnconfirmedCount = unconfirmed,
                UnresolvedCount = unresolved,
                NotAttemptedCount = notAttempted,
                Duration = duration,
                Errors = errors
            };
        }

        private sealed class StopMark
        {
            internal StopMark(Exception exception, bool cleanupDiagnostic)
            {
                Exception = exception;
                CleanupDiagnostic = cleanupDiagnostic;
            }

            internal Exception Exception { get; }
            internal bool CleanupDiagnostic { get; }
        }
    }
}
