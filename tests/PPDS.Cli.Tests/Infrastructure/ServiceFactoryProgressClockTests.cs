using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// <c>data export</c>, <c>data import</c>, <c>data copy</c> and <c>data schema</c> create their progress
/// reporter through <see cref="ServiceFactory.CreateProgressReporter"/> as the first step of the command.
/// Creating it must start <see cref="OperationClock"/>: otherwise the clock stays at zero and every
/// progress and log line reads <c>[+00:00:00.000]</c> (#2128).
/// </summary>
/// <remarks>
/// <see cref="OperationClock"/> and the console are process-global, so this class runs in the
/// non-parallel console-capture collection and restores both afterwards.
/// </remarks>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class ServiceFactoryProgressClockTests : IDisposable
{
    private readonly ManualTimeProvider _time = new();
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _error = new();

    public ServiceFactoryProgressClockTests()
    {
        OperationClock.UseTimeProvider(_time);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        Console.SetError(_originalError);
        OperationClock.UseTimeProvider(TimeProvider.System);
        _error.Dispose();
    }

    [Theory]
    [InlineData("Export")]
    [InlineData("Import")]
    [InlineData("Copy")]
    [InlineData("Schema generation")]
    public void CreateProgressReporter_TextOutput_ProgressLinesShowTimeSinceCreation(string operationName)
    {
        var reporter = ServiceFactory.CreateProgressReporter(OutputFormat.Text, operationName);

        _time.Advance(TimeSpan.FromMilliseconds(5250));
        reporter.Report(new ProgressEventArgs { Phase = MigrationPhase.Analyzing, Message = "Parsing schema..." });

        _time.Advance(TimeSpan.FromSeconds(61));
        reporter.Report(new ProgressEventArgs { Phase = MigrationPhase.Exporting, Message = "Writing output file..." });

        var lines = _error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            new[] { "[+00:00:05.250] Parsing schema...", "[+00:01:06.250] Writing output file..." },
            lines);
    }

    [Fact]
    public void CreateProgressReporter_JsonOutput_StartsTheClockForLogLines()
    {
        // With JSON output the reporter does not print the prefix, but log lines (ElapsedTimeConsoleFormatter)
        // read the same clock.
        ServiceFactory.CreateProgressReporter(OutputFormat.Json, "Export");

        _time.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(TimeSpan.FromSeconds(3), OperationClock.Elapsed);
    }

    [Fact]
    public void CreateProgressReporter_RestartsAClockStartedEarlier()
    {
        OperationClock.Start();
        _time.Advance(TimeSpan.FromSeconds(30));

        ServiceFactory.CreateProgressReporter(OutputFormat.Text, "Import");
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(TimeSpan.FromSeconds(2), OperationClock.Elapsed);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
