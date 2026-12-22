using System.Collections.Concurrent;
using System.Threading;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// The state changes one import has settled so far. The state phase adds each refusal as soon as it happens,
    /// before any progress notice, so an import that is cancelled or whose observer fails still reports it. Thread-safe.
    /// </summary>
    internal sealed class StateChangeTally
    {
        private readonly ConcurrentQueue<MigrationError> _errors = new();
        private int _attempted;

        /// <summary>Changes that were sent, that failed before they were sent, or that were not needed.</summary>
        internal int Attempted => Volatile.Read(ref _attempted);

        internal MigrationError[] Errors => _errors.ToArray();

        internal void AddAttempted() => Interlocked.Increment(ref _attempted);

        internal void AddFailed(MigrationError error) => _errors.Enqueue(error);
    }
}
