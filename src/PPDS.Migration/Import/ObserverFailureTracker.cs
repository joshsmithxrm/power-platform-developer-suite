using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Where an exception recorded by <see cref="ObserverFailureTracker"/> was thrown.
    /// </summary>
    internal enum ObserverSource
    {
        /// <summary>The progress observer, or the progress log after the file phase.</summary>
        Progress,

        /// <summary>The caller's error callback, invoked for a file rejection.</summary>
        ErrorCallback
    }

    /// <summary>
    /// Records, for one import, the exceptions thrown by its observers: the progress reporter's
    /// notifications from the file, state-transition and relationship phases (through
    /// <see cref="ImportContext.TrackedProgress"/>), its completion callback, the plugin re-enable notice, the
    /// progress log after the file phase and the file phase's error callback. <see cref="ImportContext.Progress"/> stays the
    /// caller's own reporter. The same exception object always propagates; recording happens in an exception
    /// filter, so nothing is caught or wrapped. The importer matches an exception by reference, never by
    /// its type or message, to tell an observer failure after a settled file rejection from an actual
    /// operation failure. Thread-safe.
    /// </summary>
    internal sealed class ObserverFailureTracker
    {
        private readonly ConcurrentDictionary<Exception, ObserverSource> _thrown =
            new(ReferenceEqualityComparer.Instance);

        private int _fileRejectionSettled;

        /// <summary>
        /// Whether the file phase ended with at least one rejected file, already recorded and passed to the
        /// error callback. Set once, never cleared.
        /// </summary>
        internal bool FileRejectionSettled => Volatile.Read(ref _fileRejectionSettled) != 0;

        internal void MarkFileRejectionSettled() => Volatile.Write(ref _fileRejectionSettled, 1);

        /// <summary>Gets where <paramref name="exception"/> was thrown, if one of this import's observers threw it.</summary>
        internal ObserverSource? SourceOf(Exception exception) =>
            _thrown.TryGetValue(exception, out var source) ? source : null;

        /// <summary>
        /// True when the file rejection is settled and the progress observer threw <paramref name="exception"/>.
        /// </summary>
        internal bool IsSettledProgressFailure(Exception exception) =>
            FileRejectionSettled && SourceOf(exception) == ObserverSource.Progress;

        /// <summary>Runs <paramref name="notify"/>; an exception it throws propagates unchanged after it is recorded.</summary>
        internal void Observe(Action notify, ObserverSource source)
        {
            try
            {
                notify();
            }
            catch (Exception ex) when (Record(ex, source))
            {
                // Unreachable: Record always returns false, so the exception is never caught here.
                throw;
            }
        }

        // The first source wins if the same object passes two boundaries.
        private bool Record(Exception exception, ObserverSource source)
        {
            _thrown.TryAdd(exception, source);
            return false;
        }

        /// <summary>
        /// Wraps the import's progress reporter for internal use only (<see cref="ImportContext.TrackedProgress"/>).
        /// Every call is forwarded unchanged; only exceptions are recorded. The wrapper is never exposed as
        /// <see cref="ImportContext.Progress"/>.
        /// </summary>
        internal IProgressReporter Track(IProgressReporter inner) => new TrackedProgressReporter(inner, this);

        private sealed class TrackedProgressReporter : IProgressReporter
        {
            private readonly IProgressReporter _inner;
            private readonly ObserverFailureTracker _tracker;

            public TrackedProgressReporter(IProgressReporter inner, ObserverFailureTracker tracker)
            {
                _inner = inner;
                _tracker = tracker;
            }

            public string OperationName
            {
                get => _inner.OperationName;
                set => _inner.OperationName = value;
            }

            public void Report(ProgressEventArgs args) =>
                _tracker.Observe(() => _inner.Report(args), ObserverSource.Progress);

            public void Complete(MigrationResult result) =>
                _tracker.Observe(() => _inner.Complete(result), ObserverSource.Progress);

            public void Error(Exception exception, string? context = null) =>
                _tracker.Observe(() => _inner.Error(exception, context), ObserverSource.Progress);

            public void Reset() =>
                _tracker.Observe(_inner.Reset, ObserverSource.Progress);
        }
    }
}
