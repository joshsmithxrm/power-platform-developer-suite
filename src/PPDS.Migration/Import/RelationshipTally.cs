using System.Collections.Concurrent;
using System.Threading;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// The many-to-many outcomes one import has settled so far, in the units of the relationship phase
    /// result: association targets for successes (including existing associations) and association
    /// operations for failures. The relationship processor adds an outcome as soon as it is settled,
    /// before any progress notice for it, so the importer can report it when a report write failure,
    /// an observer failure or a cancellation stops the phase before it returns. Thread-safe.
    /// </summary>
    internal sealed class RelationshipTally
    {
        private readonly ConcurrentQueue<MigrationError> _errors = new();
        private int _succeeded;
        private int _failed;

        /// <summary>Association targets settled as associated.</summary>
        internal int Succeeded => Volatile.Read(ref _succeeded);

        /// <summary>Association operations settled as failed.</summary>
        internal int Failed => Volatile.Read(ref _failed);

        internal void AddSucceeded(int targets) => Interlocked.Add(ref _succeeded, targets);

        internal void AddFailed(MigrationError error)
        {
            _errors.Enqueue(error);
            Interlocked.Increment(ref _failed);
        }

        internal MigrationError[] Errors => _errors.ToArray();

        /// <summary>The settled counts as a phase result, for an interrupted import only.</summary>
        internal PhaseResult Snapshot()
        {
            var succeeded = Succeeded;
            var failed = Failed;
            return new PhaseResult
            {
                Success = failed == 0,
                RecordsProcessed = succeeded + failed,
                SuccessCount = succeeded,
                FailureCount = failed,
                Errors = Errors
            };
        }
    }
}
