using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.ImportJobs;

namespace PPDS.Cli.Commands.ImportJobs;

/// <summary>
/// Wait for an import job to complete, and fail when the import failed.
/// </summary>
public static class WaitCommand
{
    public static Command Create()
    {
        var idArgument = RecordIdValues.Id(new Argument<string?>("id")
        {
            Description = "The import job ID"
        });

        var timeoutOption = new Option<int>("--timeout", "-t")
        {
            Description = "Maximum wait time in minutes",
            DefaultValueFactory = _ => 30
        };

        var intervalOption = new Option<int>("--interval", "-i")
        {
            Description = "Poll interval in seconds",
            DefaultValueFactory = _ => 5
        };

        var command = new Command("wait", "Wait for an import job to complete, and fail when the import failed")
        {
            idArgument,
            timeoutOption,
            intervalOption,
            ImportJobsCommandGroup.ProfileOption,
            ImportJobsCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var id = RecordIdValues.Read(parseResult, idArgument)!.Value;
            var timeout = parseResult.GetValue(timeoutOption);
            var interval = parseResult.GetValue(intervalOption);
            var profile = parseResult.GetValue(ImportJobsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(ImportJobsCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(id, timeout, interval, profile, environment, globalOptions, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        Guid importJobId,
        int timeoutMinutes,
        int intervalSeconds,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            await using var serviceProvider = await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);

            var importJobService = serviceProvider.GetRequiredService<IImportJobService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Waiting for import job {importJobId} to complete...");
            }

            return await WaitAsync(
                importJobService,
                writer,
                importJobId,
                TimeSpan.FromSeconds(intervalSeconds),
                TimeSpan.FromMinutes(timeoutMinutes),
                globalOptions.IsJsonMode,
                cancellationToken);
        }
        catch (TimeoutException ex)
        {
            var error = new StructuredError(
                ErrorCodes.Operation.Timeout,
                ex.Message,
                null,
                importJobId.ToString());
            writer.WriteError(error);
            return ExitCodes.Failure;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"waiting for import job '{importJobId}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    internal static async Task<int> WaitAsync(
        IImportJobService importJobService,
        IOutputWriter writer,
        Guid importJobId,
        TimeSpan interval,
        TimeSpan timeout,
        bool isJsonMode,
        CancellationToken cancellationToken)
    {
        var startTime = DateTime.UtcNow;
        double lastProgress = -1;

        var job = await importJobService.WaitForCompletionAsync(
            importJobId,
            interval,
            timeout,
            j =>
            {
                if (!isJsonMode && Math.Abs(j.Progress - lastProgress) >= 1)
                {
                    Console.Error.WriteLine($"  Progress: {j.Progress:F0}%");
                    lastProgress = j.Progress;
                }
            },
            cancellationToken);

        var duration = DateTime.UtcNow - startTime;

        // A finished job can have failed. Only its own record says which.
        var outcome = ImportJobOutcome.Read(await importJobService.GetDataAsync(importJobId, cancellationToken));
        if (!outcome.Succeeded)
        {
            writer.WriteError(StructuredError.Create(
                ErrorCodes.Solution.ImportFailed,
                $"Import job {importJobId} finished, but the import of solution '{job.SolutionName ?? "-"}' did not succeed. " +
                $"{outcome.Reason} Full result: ppds import-jobs data {importJobId}",
                target: importJobId.ToString()));
            return ExitCodes.Failure;
        }

        if (isJsonMode)
        {
            var output = new WaitOutput
            {
                Id = job.Id,
                SolutionName = job.SolutionName,
                Progress = job.Progress,
                IsComplete = job.IsComplete,
                HasWarnings = outcome.HasWarnings,
                CompletedOn = job.CompletedOn,
                DurationSeconds = duration.TotalSeconds
            };
            writer.WriteSuccess(output);
        }
        else
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Import job completed {(outcome.HasWarnings ? "with warnings " : "")}in {duration.TotalSeconds:F1} seconds.");
            Console.Error.WriteLine($"  Solution: {job.SolutionName ?? "-"}");
            Console.Error.WriteLine($"  Progress: {job.Progress:F0}%");
            if (outcome.HasWarnings)
            {
                Console.Error.WriteLine($"  Warnings: ppds import-jobs data {importJobId}");
            }
        }

        return ExitCodes.Success;
    }

    #region Output Models

    private sealed class WaitOutput
    {
        [JsonPropertyName("id")]
        public Guid Id { get; set; }

        [JsonPropertyName("solutionName")]
        public string? SolutionName { get; set; }

        [JsonPropertyName("progress")]
        public double Progress { get; set; }

        [JsonPropertyName("isComplete")]
        public bool IsComplete { get; set; }

        [JsonPropertyName("hasWarnings")]
        public bool HasWarnings { get; set; }

        [JsonPropertyName("completedOn")]
        public DateTime? CompletedOn { get; set; }

        [JsonPropertyName("durationSeconds")]
        public double DurationSeconds { get; set; }
    }

    #endregion
}
