using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Commands.ImportJobs;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.ImportJobs;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.ImportJobs;

/// <summary>
/// A finished import job can have failed (#2244). The real service reads the job from a stand-in for Dataverse.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
public class WaitCommandTests
{
    private const string ComponentFailure =
        "<entity><result result=\"failure\" errorcode=\"0x8004F105\" errortext=\"A ribbon item is missing.\" /></entity>";

    private readonly Guid _jobId = Guid.NewGuid();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedJob_ExitsWithFailureAndGivesTheReason(bool json)
    {
        var data = Record("failure", "Some dependencies are missing", "-2147188685");

        // At 100 percent too: progress does not say how the import ended.
        var (exitCode, stdout, stderr) = await WaitAsync(data, json, progress: 100);

        exitCode.Should().Be(ExitCodes.Failure);
        var text = stderr;
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            output.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
            var error = output.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("Solution.ImportFailed");
            error.GetProperty("target").GetString().Should().Be(_jobId.ToString());
            text = error.GetProperty("message").GetString()!;
        }

        text.Should().Contain("solution 'Contoso' did not succeed")
            .And.Contain("Some dependencies are missing. (0x80048033)")
            .And.Contain($"ppds import-jobs data {_jobId}");
        (stdout + stderr).Should().NotContain("completed");
    }

    [Theory]
    [InlineData("success", false, false)]
    [InlineData("success", true, false)]
    [InlineData("warning", false, true)]
    [InlineData("warning", true, true)]
    public async Task SuccessfulJob_ExitsWithSuccess_AlsoWhenASingleComponentFailed(string stated, bool json, bool warnings)
    {
        var (exitCode, stdout, stderr) = await WaitAsync(Record(stated, "", "0", ComponentFailure), json, progress: 100);

        exitCode.Should().Be(ExitCodes.Success);
        if (json)
        {
            using var output = JsonDocument.Parse(stdout);
            output.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
            output.RootElement.GetProperty("data").GetProperty("hasWarnings").GetBoolean().Should().Be(warnings);
        }
        else
        {
            stderr.Should().Contain(warnings ? "completed with warnings in" : "completed in");
        }
    }

    [Theory]
    [InlineData(null, "no readable result")]
    [InlineData("", "no readable result")]
    [InlineData("<importexportxml succeeded=\"success\"", "no readable result")]
    [InlineData("<importexportxml progress=\"100\" />", "does not say whether it succeeded")]
    [InlineData("<importexportxml succeeded=\"cancelled\" />", "'cancelled', without a reason")]
    public async Task JobThatDoesNotStateASuccess_ExitsWithFailure(string? data, string reason)
    {
        var (exitCode, _, stderr) = await WaitAsync(data, json: false, progress: 100);

        exitCode.Should().Be(ExitCodes.Failure);
        stderr.Should().Contain(reason);
    }

    [Fact]
    public void Reason_WithoutOneForTheJob_NamesTheFirstFailedComponents()
    {
        var failures = string.Concat(Enumerable.Range(1, 5).Select(i =>
            $"<result result=\"failure\" errorcode=\"0x{i}\" errortext=\"Problem {i}\" />")) +
            "<result result=\"success\" errorcode=\"0\" errortext=\"Not this\" />";

        var outcome = ImportJobOutcome.Read(Record("failure", "", "0", failures + failures));

        outcome.Succeeded.Should().BeFalse();
        outcome.Reason.Should().Be("Problem 1. (0x1) Problem 2. (0x2) Problem 3. (0x3) 2 more.");
    }

    // The outcome of a real job, whose own message does not say that a file is missing from the package.
    [Fact]
    public void Reason_GivesTheJobsMessageOnce_ThenWhatFailed()
    {
        const string general = "Cannot add a Root Component agt_b.js of type 61 because it is not in the target system.";

        var outcome = ImportJobOutcome.Read(Record("failure", general, "-2147188705",
            $"<result result=\"failure\" errorcode=\"0\" errortext=\"{general}\" />" +
            "<result result=\"failure\" errorcode=\"0x8004F11A\" errortext=\"The web resource file was not found.\" />" +
            $"<result result=\"failure\" errorcode=\"0x8004801F\" errortext=\"{general}\" />"));

        outcome.Reason.Should().Be($"{general} (0x8004801F) The web resource file was not found. (0x8004F11A)");
    }

    // The root element of a real job's data has these attributes.
    private static string Record(string succeeded, string status, string errorCode, string components = "") =>
        $"<importexportxml start=\"1\" stop=\"2\" progress=\"100\" processed=\"true\" errorcode=\"{errorCode}\" " +
        $"succeeded=\"{succeeded}\" status=\"{status}\">{components}</importexportxml>";

    private async Task<(int ExitCode, string Stdout, string Stderr)> WaitAsync(string? data, bool json, double progress)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                // Like Dataverse, return only the columns that were asked for.
                var columns = ((QueryExpression)query).ColumnSet.Columns;
                var all = new Dictionary<string, object?>
                {
                    [ImportJob.Fields.SolutionName] = "Contoso",
                    [ImportJob.Fields.Progress] = progress,
                    [ImportJob.Fields.CompletedOn] = DateTime.UtcNow,
                    [ImportJob.Fields.Data] = data
                };
                var row = new Entity(ImportJob.EntityLogicalName, _jobId);
                foreach (var (name, value) in all.Where(c => c.Value != null && columns.Contains(c.Key)))
                {
                    row[name] = value;
                }

                return new EntityCollection([row]);
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var originalError = Console.Error;
        try
        {
            Console.SetError(stderr);
            IOutputWriter writer = json ? new JsonOutputWriter(stdout) : new TextOutputWriter();
            var exitCode = await WaitCommand.WaitAsync(
                new ImportJobService(pool.Object, NullLogger<ImportJobService>.Instance), writer, _jobId,
                TimeSpan.FromMilliseconds(1), TimeSpan.FromMinutes(1), json, CancellationToken.None);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetError(originalError);
        }
    }
}
