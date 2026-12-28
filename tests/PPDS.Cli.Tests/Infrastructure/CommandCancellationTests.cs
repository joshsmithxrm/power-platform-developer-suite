using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>Ctrl+C during a long write lets the command say what was written; a second one ends it at once (#2620).</summary>
[Trait("Category", "Unit")]
public sealed class CommandCancellationTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-signal-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public async Task CtrlC_DuringARequestOfMoreThanTwoSeconds_ReportsTheCounts()
    {
        var (exit, output, error) = await RunAsync(slowSeconds: 4, signals: 1);

        Assert.Contains("Press Ctrl+C again to end now.", error);
        using var json = JsonDocument.Parse(output);
        var data = json.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("cancelled").GetBoolean());
        Assert.Equal((4, 0, 0, 2), (Count("deletedCount"), Count("failedCount"), Count("unconfirmedCount"), Count("notAttemptedCount")));
        Assert.Equal(ExitCodes.Failure, exit);

        int Count(string name) => data.GetProperty(name).GetInt32();
    }

    [Fact]
    public async Task CtrlC_WhileARecordIsCreated_WaitsAndReportsItsId()
    {
        var (exit, output, error) = await StartAsync(slowSeconds: 4, signals: 1,
            "create", "--entity", "account", "--set", "name=Contoso", "--force", "--output-format", "json");

        Assert.Contains("Press Ctrl+C again to end now.", error);
        using var json = JsonDocument.Parse(output);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("createdCount").GetInt32());
        Assert.NotEqual(Guid.Empty, data.GetProperty("recordId").GetGuid());
        Assert.Equal(ExitCodes.Success, exit);
    }

    [Fact]
    public async Task SecondCtrlC_EndsTheProcessWithoutWaiting()
    {
        var (exit, output, error) = await RunAsync(slowSeconds: 3600, signals: 2);

        Assert.Equal(130, exit);
        Assert.Empty(output);
        Assert.Contains("They may still be carried out", error);
    }

    /// <summary>
    /// Windows calls the handler of a second Ctrl+C only after the first one has returned, so that one must not wait for the
    /// command. The calls here come one after the other, as they do there.
    /// </summary>
    [Fact]
    public async Task CtrlC_HandlerReturnsBeforeTheCommandEnds_SoThatASecondOneIsHeard()
    {
        using var writing = CommandCancellation.Writing();
        using var cancel = new CancellationTokenSource();
        // Not disposed: the thread of the first press may still write when the test ends, and a closed writer would
        // throw there and take the test host down.
        var error = new StringWriter();
        var cancellation = new CommandCancellation(new TaskCompletionSource<int>().Task, cancel, TextWriter.Synchronized(error));

        var signals = Task.Run(() =>
        {
            cancellation.OnSignal(new PosixSignalContext(PosixSignal.SIGINT), 130);
            cancellation.OnSignal(new PosixSignalContext(PosixSignal.SIGINT), 130);
        });

        // Far below the two minutes that a writing command gets.
        await signals.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(130, await cancellation.Outcome.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("They may still be carried out", error.ToString());
    }

    [Fact]
    public async Task FirstSignal_CancelsAndWaitsForACommandThatIsWriting()
    {
        var command = new TaskCompletionSource<int>();
        using var cancel = new CancellationTokenSource();
        using var error = new StringWriter();
        var cancellation = new CommandCancellation(command.Task, cancel, error);

        var signal = Task.Run(() => cancellation.Stop(130, TimeSpan.FromMinutes(10)));
        await HangBackstop.WaitAsync(Task.Run(() => cancel.Token.WaitHandle.WaitOne()), "the command to be cancelled");
        Assert.False(cancellation.Outcome.IsCompleted);
        command.SetResult(ExitCodes.Failure);

        Assert.Equal(ExitCodes.Failure, await HangBackstop.WaitAsync(cancellation.Outcome, "the outcome"));
        await HangBackstop.WaitAsync(signal, "the signal to be handled");
        Assert.Contains("Waiting up to 600 seconds", error.ToString());
    }

    [Fact]
    public async Task WritingCommandThatDoesNotEndInTime_IsEndedWithAWarning()
    {
        using var cancel = new CancellationTokenSource();
        using var error = new StringWriter();
        var cancellation = new CommandCancellation(new TaskCompletionSource<int>().Task, cancel, error);

        cancellation.Stop(143, TimeSpan.FromMilliseconds(1));

        Assert.Equal(143, await HangBackstop.WaitAsync(cancellation.Outcome, "the outcome"));
        Assert.Contains(Environment.NewLine + Environment.NewLine + "Ended before the requests", error.ToString());
    }

    [Fact]
    public async Task CommandThatIsNotWriting_IsEndedAfterTheDefaultLimitWithoutAMessage()
    {
        using var cancel = new CancellationTokenSource();
        using var error = new StringWriter();
        var cancellation = new CommandCancellation(new TaskCompletionSource<int>().Task, cancel, error);

        cancellation.Stop(130, writeLimit: null);

        Assert.Equal(130, await HangBackstop.WaitAsync(cancellation.Outcome, "the outcome"));
        Assert.Empty(error.ToString());
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(int slowSeconds, int signals)
    {
        var ids = Path.Combine(_folder.FullName, "ids.csv");
        await File.WriteAllTextAsync(ids, "accountid\n" + string.Join("\n", Enumerable.Range(0, 6).Select(_ => Guid.NewGuid())) + "\n");
        return await StartAsync(slowSeconds, signals,
            "delete", "--entity", "account", "--file", ids, "--force", "--batch-size", "2", "--output-format", "json");
    }

    private async Task<(int Exit, string Output, string Error)> StartAsync(int slowSeconds, int signals, params string[] command)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])[typeof(SignalTestProcess).Assembly.Location, $"{slowSeconds}", .. command])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["PPDS_CONFIG_DIR"] = _folder.FullName;
        if (OperatingSystem.IsWindows())
        {
            // A console of its own, without a window: Ctrl+C reaches every process of a console, so in this one's it would
            // stop the test run too.
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
        }

        using var process = Process.Start(start)!;
        using var bound = new CancellationTokenSource(HangBackstop.Bound);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(bound.Token);
            var error = await ReadToAsync(process.StandardError, SignalTestProcess.UnderWay, bound.Token);
            Interrupt(process);
            if (signals == 2)
            {
                error += await ReadToAsync(process.StandardError, "Press Ctrl+C again", bound.Token);
                Interrupt(process);
            }

            error += await process.StandardError.ReadToEndAsync(bound.Token);
            await process.WaitForExitAsync(bound.Token);
            return (process.ExitCode, await output, error);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static async Task<string> ReadToAsync(StreamReader reader, string text, CancellationToken cancellationToken)
    {
        var read = "";
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            read += line + "\n";
            if (line.Contains(text)) return read;
        }

        throw new InvalidOperationException($"The process ended without writing '{text}': {read}");
    }

    private static void Interrupt(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            process.StandardInput.WriteLine(); // The process presses Ctrl+C in its own console.
            process.StandardInput.Flush();
            return;
        }

        using var kill = Process.Start(new ProcessStartInfo("kill", ["-INT", $"{process.Id}"]) { UseShellExecute = false })!;
        kill.WaitForExit();
    }
}
