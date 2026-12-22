using System.Text.Json;
using FluentAssertions;
using PPDS.Cli.Commands.ImportJobs;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.ImportJobs;

/// <summary>A failed import job has ended too, so "Complete" does not say how it ended (#2244).</summary>
[Collection(nameof(ConsoleCaptureCollection))]
public class ImportJobStatusOutputTests
{
    public static TheoryData<double, bool, string> Jobs() => new()
    {
        { 76.9, true, "Failed" },
        { 100, true, "Succeeded" },
        { 40, false, "In Progress" }
    };

    [Theory]
    [MemberData(nameof(Jobs))]
    public void Get_SaysHowTheImportEnded(double progress, bool ended, string status)
    {
        var job = Job(progress, ended);

        Capture(() => GetCommand.WriteJob(job, "https://example.test", false, new TextOutputWriter())).Should()
            .MatchRegex($@"Status: +{status}\r?\n").And.NotContain("Complete\n").And.NotContain("Complete\r");

        using var json = JsonDocument.Parse(Capture(() => GetCommand.WriteJob(job, "https://example.test", true, new JsonOutputWriter())));
        var data = json.RootElement.GetProperty("data");
        data.GetProperty("status").GetString().Should().Be(status);
        data.GetProperty("isComplete").GetBoolean().Should().Be(ended);
    }

    [Theory]
    [MemberData(nameof(Jobs))]
    public void List_SaysHowEachImportEnded(double progress, bool ended, string status)
    {
        var job = Job(progress, ended);

        var row = Capture(() => ListCommand.WriteJobs([job], false, new TextOutputWriter()))
            .Split('\n').Single(line => line.StartsWith("Contoso", StringComparison.Ordinal));
        row.Should().Contain($"% {new string(' ', 10 - $"{progress:F0}%".Length)}{status} ").And.NotContain("Complete");

        using var json = JsonDocument.Parse(Capture(() => ListCommand.WriteJobs([job], true, new JsonOutputWriter())));
        var item = json.RootElement.GetProperty("data").GetProperty("importJobs")[0];
        item.GetProperty("status").GetString().Should().Be(status);
        item.GetProperty("isComplete").GetBoolean().Should().Be(ended);
    }

    private static ImportJobInfo Job(double progress, bool ended)
    {
        var started = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        return new ImportJobInfo(Guid.NewGuid(), "Contoso", "Contoso", null, progress, started, ended ? started.AddMinutes(1) : null, started, ended);
    }

    private static string Capture(Action write)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(output);
            write();
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }

        return output.ToString();
    }
}
