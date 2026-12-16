using System;
using System.Collections.Concurrent;
using System.Threading;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// The deferred-field outcomes one import has confirmed so far, in the units of the deferred phase result:
    /// records updated, and records that failed because a lookup could not be resolved. The deferred processor
    /// records an unresolved lookup once, where it finds it (only with <see cref="ImportOptions.ContinueOnError"/>;
    /// a strict run reports them through its exception). It records updates only when they are confirmed: a bulk
    /// call's successes when that call returns, and an individual update as soon as it succeeds. A bulk call that
    /// never returned is unknown and is not counted. The importer reports these counts when this import's own
    /// report write failure or a cancellation stops the phase before it returns, and when the phase stops on an
    /// exception it marked here (<see cref="MarkStop"/>). Thread-safe.
    /// </summary>
    internal sealed class DeferredTally
    {
        private readonly ConcurrentQueue<MigrationError> _unresolved = new();
        private int _updated;
        private int _rejected;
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

        internal void AddUnresolved(MigrationError error) => _unresolved.Enqueue(error);

        /// <summary>
        /// Marks, by reference, the exception a strict run's deferred phase is about to stop with, so the importer
        /// keeps the confirmed counts for it (#2218). Only two stops are marked: an ordinary client release failure
        /// after a confirmed update (<paramref name="cleanupDiagnostic"/> is true: the stop's error row is a
        /// diagnostic, not a failed record), and an ordinary update rejection whose client release then threw an
        /// interruption (false: the rejection is the record's failure and is already counted here). Any other
        /// strict ordinary stop is not marked and keeps the phase's own outcome (#1945). The exception is never
        /// matched by type or message.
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
        /// Whether <paramref name="exception"/> is the marked release failure after a confirmed update, whose
        /// error row is a diagnostic rather than a failed record.
        /// </summary>
        internal bool IsCleanupStop(Exception exception) =>
            exception != null && Volatile.Read(ref _stop) is { CleanupDiagnostic: true } mark &&
            ReferenceEquals(mark.Exception, exception);

        /// <summary>The confirmed outcomes as a phase result, for an interrupted import only.</summary>
        internal PhaseResult Snapshot()
        {
            var updated = Updated;
            var rejected = Volatile.Read(ref _rejected);
            var unresolved = _unresolved.ToArray();
            var failures = rejected + unresolved.Length;
            return new PhaseResult
            {
                Success = failures == 0,
                RecordsProcessed = updated + failures,
                SuccessCount = updated,
                FailureCount = failures,
                Errors = unresolved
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
