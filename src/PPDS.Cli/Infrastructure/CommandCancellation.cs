using System.CommandLine;
using System.Runtime.InteropServices;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Runs a command and ends it on Ctrl+C or a termination signal. The first signal cancels the command, which then has a
/// limited time to end by itself. While it writes records that is long enough for the requests already sent, so that it can
/// still say what was written (#2620). A second signal ends the process at once.
/// </summary>
internal sealed class CommandCancellation
{
    /// <summary>How long a command has to end by itself. The parser's own default.</summary>
    internal static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(2);

    /// <summary>How long a command that writes records has. Dataverse gives up on an operation after two minutes too.</summary>
    internal static readonly TimeSpan WriteLimit = TimeSpan.FromMinutes(2);

    private static int s_writes;

    private readonly Task<int> _command;
    private readonly CancellationTokenSource _cancel;
    private readonly TextWriter _error;
    private readonly TaskCompletionSource<int> _forced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _signals;

    internal CommandCancellation(Task<int> command, CancellationTokenSource cancel, TextWriter error)
    {
        _command = command;
        _cancel = cancel;
        _error = error;
    }

    /// <summary>The exit code of the command, or that of the signal when the process has to end without it.</summary>
    internal Task<int> Outcome => WaitAsync();

    /// <summary>Says that records are being written until the result is disposed.</summary>
    public static IDisposable Writing()
    {
        Interlocked.Increment(ref s_writes);
        return new WriteScope();
    }

    /// <summary>Runs the parsed command line and returns its exit code, or 130 or 143 when a signal ended it.</summary>
    public static async Task<int> InvokeAsync(ParseResult parseResult, InvocationConfiguration configuration)
    {
        // Signals are handled here: the parser ends every command after one fixed time.
        configuration.ProcessTerminationTimeout = null;
        using var cancel = new CancellationTokenSource();
        var cancellation = new CommandCancellation(parseResult.InvokeAsync(configuration, cancel.Token), cancel, Console.Error);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal => cancellation.OnSignal(signal, 130));
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => cancellation.OnSignal(signal, 143));
        return await cancellation.Outcome;
    }

    /// <summary>
    /// Handles one signal. For Ctrl+C it returns at once and waits elsewhere, because Windows doesn't report a second one
    /// before the first was handled. For a termination signal it waits here, because Windows ends the process as soon as
    /// that was handled.
    /// </summary>
    internal void OnSignal(PosixSignalContext signal, int exitCode)
    {
        signal.Cancel = true;
        TimeSpan? writeLimit = Volatile.Read(ref s_writes) > 0 ? WriteLimit : null;
        if (signal.Signal == PosixSignal.SIGINT)
            new Thread(() => Stop(exitCode, writeLimit)) { IsBackground = true, Name = "Ctrl+C" }.Start();
        else
            Stop(exitCode, writeLimit);
    }

    /// <summary>Stops the command. Returns when it has ended or the process may end without it.</summary>
    /// <param name="exitCode">The exit code if the command does not end in time.</param>
    /// <param name="writeLimit">How long to wait for writes, or null when the command is not writing.</param>
    internal void Stop(int exitCode, TimeSpan? writeLimit)
    {
        if (Interlocked.Increment(ref _signals) > 1)
        {
            End(exitCode, writeLimit != null);
            return;
        }

        if (writeLimit is { } wait)
        {
            // The progress line has no line break of its own.
            _error.WriteLine();
            _error.WriteLine($"Stopping. Waiting up to {wait.TotalSeconds:F0} seconds for the requests already sent. Press Ctrl+C again to end now.");
        }

        try
        {
            _cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return; // The command has just ended.
        }

        if (Task.WaitAny([_command, _forced.Task], writeLimit ?? DefaultLimit) < 0)
            End(exitCode, writeLimit != null);
    }

    private void End(int exitCode, bool writing)
    {
        if (writing && !_command.IsCompleted)
        {
            // The progress line may have been written again since the first message.
            _error.WriteLine();
            _error.WriteLine("Ended before the requests already sent were answered. They may still be carried out: " +
                "check the environment before you run the command again.");
        }

        _forced.TrySetResult(exitCode);
    }

    private async Task<int> WaitAsync() => await await Task.WhenAny(_command, _forced.Task);

    private sealed class WriteScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref s_writes);
        }
    }
}
