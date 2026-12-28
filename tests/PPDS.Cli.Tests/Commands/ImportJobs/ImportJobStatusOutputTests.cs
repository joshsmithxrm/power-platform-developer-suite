using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands.ImportJobs;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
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
    public async Task Get_SaysHowTheImportEnded(double progress, bool ended, string status)
    {
        var job = Job(progress, ended);
        status = await ReadStatusAsync(job, $"<importexportxml succeeded=\"{(progress < 100 ? "failure" : "success")}\" />", status);

        Capture(() => GetCommand.WriteJob(job, status, "Why", "https://example.test", false, new TextOutputWriter())).Should()
            .MatchRegex($@"Status: +{status}\r?\n +Reason: +Why\r?\n").And.NotContain("Complete\n").And.NotContain("Complete\r");

        using var json = JsonDocument.Parse(Capture(() => GetCommand.WriteJob(job, status, "Why", "https://example.test", true, new JsonOutputWriter())));
        var data = json.RootElement.GetProperty("data");
        data.GetProperty("status").GetString().Should().Be(status);
        data.GetProperty("reason").GetString().Should().Be("Why");
        data.GetProperty("isComplete").GetBoolean().Should().Be(ended);
    }

    [Fact]
    public void Get_WithoutAMakerLink_LeavesItOutOfTheJson()
    {
        using var json = JsonDocument.Parse(Capture(() => GetCommand.WriteJob(Job(100, true), "Succeeded", null, null, true, new JsonOutputWriter())));

        json.RootElement.GetProperty("data").TryGetProperty("makerUrl", out _).Should().BeFalse();
    }

    // The progress does not prove a success or a failure, so the list claims neither.
    [Theory]
    [InlineData(76.9, true, "Ended early")]
    [InlineData(100, true, "Completed")]
    [InlineData(40, false, "In Progress")]
    public void List_SaysOnlyHowFarEachImportCame(double progress, bool ended, string status)
    {
        var job = Job(progress, ended);

        var row = Capture(() => ListCommand.WriteJobs([job], false, new TextOutputWriter()))
            .Split('\n').Single(line => line.StartsWith("Contoso", StringComparison.Ordinal));
        row.Should().Contain($"% {new string(' ', 10 - $"{progress:F0}%".Length)}{status} ");

        using var json = JsonDocument.Parse(Capture(() => ListCommand.WriteJobs([job], true, new JsonOutputWriter())));
        var item = json.RootElement.GetProperty("data").GetProperty("importJobs")[0];
        item.GetProperty("status").GetString().Should().Be(status);
        item.GetProperty("isComplete").GetBoolean().Should().Be(ended);
    }

    // The result decides, not the progress, as in import-jobs wait.
    [Theory]
    [InlineData("<importexportxml succeeded=\"warning\" />", "Succeeded")]
    [InlineData("<importexportxml succeeded=\"failure\" />", "Failed")]
    [InlineData("<importexportxml succeeded=\"other\" />", "Unknown")]
    [InlineData("<importexportxml />", "Unknown")]
    [InlineData("<importexportxml", "Unknown")]
    [InlineData(null, "Unknown")]
    public async Task Get_AtFullProgress_GoesByTheResult(string? data, string status) =>
        await ReadStatusAsync(Job(100, true), data, status);

    [Theory]
    [InlineData("<importexportxml succeeded=\"failure\" status=\"No site map\" />", "Failed", "No site map.")]
    [InlineData("<importexportxml succeeded=\"success\" />", "Succeeded", null)]
    [InlineData(null, "Unknown", "The job has no readable result.")]
    public void TheDaemon_AnswersAnOpenedJobWithItsOwnResult(string? data, string status, string? reason)
    {
        var dto = RpcMethodHandler.MapImportJobToDetailDto(Job(100, true), data);
        (dto.Status, dto.Reason, dto.Data).Should().Be((status, reason, data));
    }

    // Dataverse refuses Contains on this column, which has no full-text index.
    [Fact]
    public async Task ListBySolution_AsksForNamesThatContainTheText()
    {
        QueryExpression? sent = null;
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback((QueryBase query, CancellationToken _) => sent = (QueryExpression)query)
            .ReturnsAsync(new EntityCollection());
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        await new ImportJobService(pool.Object, NullLogger<ImportJobService>.Instance).ListAsync("ontos");

        var condition = sent!.Criteria.Conditions.Should().ContainSingle().Which;
        (condition.AttributeName, condition.Operator, condition.Values.Single()).Should()
            .Be(("solutionname", ConditionOperator.Like, "%ontos%"));
    }

    private static async Task<string> ReadStatusAsync(ImportJobInfo job, string? data, string expected)
    {
        var service = new Mock<IImportJobService>();
        service.Setup(s => s.GetDataAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(data);
        var (status, reason) = await GetCommand.ReadStatusAsync(service.Object, job, CancellationToken.None);
        status.Should().Be(expected);
        (reason != null).Should().Be(expected is "Failed" or "Unknown", "a success needs no reason");
        return status;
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
