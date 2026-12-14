using System.Runtime.CompilerServices;

namespace PPDS.Cli.Tui.Infrastructure;

/// <summary>
/// Extension methods for fire-and-forget async patterns with centralized error reporting.
/// Replaces scattered #pragma warning disable PPDS013 blocks.
/// </summary>
internal static class AsyncHelper
{
    /// <summary>
    /// Runs a task fire-and-forget with error reporting via the error service.
    /// </summary>
    /// <param name="errorService">The error service to report failures to.</param>
    /// <param name="task">The task to run.</param>
    /// <param name="context">Context string for error reporting (e.g., "SwitchProfile").</param>
    /// <param name="caller">Auto-populated caller method name.</param>
    public static void FireAndForget(
        this ITuiErrorService errorService,
        Task task,
        string context,
        [CallerMemberName] string? caller = null)
    {
#pragma warning disable PPDS013 // Intentional fire-and-forget — this IS the centralized handler
        _ = ReportFaultWhenComplete(errorService, task, context, caller);
#pragma warning restore PPDS013
    }

    /// <summary>
    /// The continuation behind <see cref="FireAndForget"/>: reports <paramref name="task"/>'s fault, if any, to
    /// <paramref name="errorService"/>. <see cref="FireAndForget"/> discards the returned task; it is exposed so
    /// tests can wait for the continuation to finish instead of for a fixed time (#1843).
    /// </summary>
    /// <returns>A task that completes when the continuation has run.</returns>
    internal static Task ReportFaultWhenComplete(
        ITuiErrorService errorService,
        Task task,
        string context,
        string? caller)
    {
        return task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                errorService.ReportError(
                    "Background operation failed",
                    t.Exception,
                    $"{context} (from {caller})");
            }
        }, TaskScheduler.Default);
    }
}
