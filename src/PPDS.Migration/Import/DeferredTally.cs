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
    /// report write failure or a cancellation stops the phase before it returns. Thread-safe.
    /// </summary>
    internal sealed class DeferredTally
    {
        private readonly ConcurrentQueue<MigrationError> _unresolved = new();
        private int _updated;
        private int _rejected;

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
    }
}
