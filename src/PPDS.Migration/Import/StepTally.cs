using System.Collections.Concurrent;
using System.Threading;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// What one step after the record writes has done so far, for an import that stops before the step returns.
    /// The step updates it before any progress notice. Thread-safe.
    /// </summary>
    internal sealed class StepTally
    {
        private readonly ConcurrentQueue<MigrationError> _errors = new();
        private int _started;
        private int _settled;

        /// <summary>Items that were sent, or that needed no request. The rest were not attempted.</summary>
        internal int Started => Volatile.Read(ref _started);

        /// <summary>Items that were sent and got no answer.</summary>
        internal int NotConfirmed => Started - Volatile.Read(ref _settled);

        /// <summary>The refusals of a step that keeps no list of its own outside the step.</summary>
        internal MigrationError[] Errors => _errors.ToArray();

        internal void Start(int items = 1) => Interlocked.Add(ref _started, items);

        internal void Settle(int items = 1) => Interlocked.Add(ref _settled, items);

        internal void AddError(MigrationError error) => _errors.Enqueue(error);
    }
}
