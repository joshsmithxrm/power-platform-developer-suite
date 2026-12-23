using System;
using System.Threading;

namespace PPDS.Migration.Progress;

/// <summary>
/// Provides elapsed time since the current operation started.
/// Call <see cref="Start"/> at the beginning of each CLI command.
/// </summary>
/// <remarks>
/// <para>
/// This is the single source of truth for elapsed time in CLI output.
/// Both progress reporters and log formatters should read from this clock
/// to ensure consistent timestamps.
/// </para>
/// </remarks>
internal static class OperationClock
{
    private static State _state = new(TimeProvider.System, null);

    /// <summary>
    /// Gets the elapsed time since <see cref="Start"/> was called.
    /// Returns <see cref="TimeSpan.Zero"/> if not started.
    /// </summary>
    public static TimeSpan Elapsed
    {
        get
        {
            var state = Volatile.Read(ref _state);
            return state.StartTimestamp is { } start ? state.Time.GetElapsedTime(start) : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Starts or restarts the operation clock.
    /// Call at the beginning of each CLI command.
    /// </summary>
    public static void Start()
    {
        var state = Volatile.Read(ref _state);
        Volatile.Write(ref _state, state with { StartTimestamp = state.Time.GetTimestamp() });
    }

    /// <summary>
    /// Replaces the time source and leaves the clock not started. For tests only.
    /// </summary>
    internal static void UseTimeProvider(TimeProvider time) =>
        Volatile.Write(ref _state, new State(time ?? throw new ArgumentNullException(nameof(time)), null));

    private sealed record State(TimeProvider Time, long? StartTimestamp);
}
