using System;
using System.Threading;
using PPDS.Auth.Credentials;

namespace PPDS.Auth.Pooling;

/// <summary>Tracks the interactive portion of one seed connection, across its async token callbacks.</summary>
internal sealed class ConnectionAttempt : IDisposable
{
    private static readonly AsyncLocal<ConnectionAttempt?> Current = new();
    private readonly ConnectionAttempt? _previous;
    private readonly CancellationTokenSource _deadline;
    private readonly TimeSpan _connectionTimeout;
    private readonly TimeProvider _clock;
    private readonly long _started;
    private TimeSpan _remaining;
    private bool _finished;
    internal bool Prompted { get; private set; }
    internal bool InPrompt { get; private set; }

    internal ConnectionAttempt(CancellationTokenSource deadline, TimeSpan connectionTimeout, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _deadline = deadline;
        _connectionTimeout = connectionTimeout;
        _previous = Current.Value;
        Current.Value = this;
    }

    internal static IDisposable? BeginPrompt()
    {
        var attempt = Current.Value;
        if (attempt == null) return null;
        lock (attempt)
        {
            if (attempt._finished) throw new OperationCanceledException("The connection attempt has ended.");
            attempt._deadline.Token.ThrowIfCancellationRequested();
            if (attempt.Prompted)
                throw new AuthenticationException("A sign-in was already attempted for this connection.");
            attempt._remaining = attempt._connectionTimeout - attempt._clock.GetElapsedTime(attempt._started);
            if (attempt._remaining <= TimeSpan.Zero)
                throw new TimeoutException("The connection timed out before sign-in could start.");
            attempt.Prompted = true;
            attempt.InPrompt = true;
            attempt._deadline.CancelAfter(TimeSpan.FromMinutes(5));
            return new Prompt(attempt);
        }
    }

    private sealed class Prompt(ConnectionAttempt attempt) : IDisposable
    {
        public void Dispose()
        {
            lock (attempt)
            {
                if (!attempt._finished && !attempt._deadline.IsCancellationRequested)
                {
                    attempt.InPrompt = false;
                    attempt._deadline.CancelAfter(attempt._remaining);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (this) { _finished = true; }
        Current.Value = _previous;
    }
}
