using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Solutions;

namespace PPDS.Cli.Commands.Solutions;

/// <summary>
/// Import a solution from a ZIP file.
/// </summary>
public static class ImportCommand
{
    public static Command Create() => Create(connect: null);

    /// <summary>Creates the command. <paramref name="connect"/> replaces the profile connection in tests.</summary>
    internal static Command Create(Func<CancellationToken, Task<ServiceProvider>>? connect)
    {
        var fileArgument = new Argument<FileInfo>("file")
        {
            Description = "The solution ZIP file to import"
        };

        var overwriteOption = new Option<bool>("--overwrite", "-w")
        {
            Description = "For a managed solution: replace unmanaged customizations of its components in the target. Without it they are kept. An unmanaged solution always replaces them"
        };

        var publishWorkflowsOption = new Option<bool>("--publish-workflows")
        {
            Description = "Ask Dataverse to activate the classic workflows in the solution. A new cloud flow is on or off as in the solution, and an existing one keeps its state, with or without this option"
        };

        var confirmOption = EnvironmentConfirmation.CreateOption();

        var command = new Command("import", "Import a solution from a ZIP file")
        {
            fileArgument,
            overwriteOption,
            publishWorkflowsOption,
            confirmOption,
            SolutionsCommandGroup.ProfileOption,
            SolutionsCommandGroup.EnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var file = parseResult.GetValue(fileArgument)!;
            var overwrite = parseResult.GetValue(overwriteOption);
            var publishWorkflows = parseResult.GetValue(publishWorkflowsOption);
            var confirmedEnvironment = parseResult.GetValue(confirmOption);
            var profile = parseResult.GetValue(SolutionsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(SolutionsCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(file, overwrite, publishWorkflows, confirmedEnvironment, profile, environment, globalOptions, cancellationToken, connect);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        FileInfo file,
        bool overwrite,
        bool publishWorkflows,
        string? confirmedEnvironment,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? connect)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            if (!file.Exists)
            {
                var error = new StructuredError(
                    ErrorCodes.Validation.FileNotFound,
                    $"File not found: {file.FullName}",
                    null,
                    file.FullName);
                writer.WriteError(error);
                return ExitCodes.InvalidArguments;
            }

            await using var serviceProvider = connect is not null
                ? await connect(cancellationToken)
                : await ProfileServiceFactory.CreateFromProfilesAsync(
                    profile,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken);

            var solutionService = serviceProvider.GetRequiredService<ISolutionService>();
            var solutionZip = await File.ReadAllBytesAsync(file.FullName, cancellationToken);
            var managed = SolutionFile.IsManaged(solutionZip);

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            await EnvironmentConfirmation.EnsureAsync(
                serviceProvider, "solutions.import", confirmedEnvironment, mayAsk: !globalOptions.IsJsonMode, cancellationToken);

            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"Importing solution: {file.Name}...");
                Console.Error.WriteLine($"  {DescribeOverwrite(managed, overwrite)}");
                Console.Error.WriteLine($"  Activating classic workflows: {(publishWorkflows ? "requested" : "not requested")} (--publish-workflows)");
            }

            var importJobId = await solutionService.ImportAsync(solutionZip, overwrite, publishWorkflows, cancellationToken);

            if (globalOptions.IsJsonMode)
            {
                var output = new ImportOutput
                {
                    ImportJobId = importJobId,
                    FileName = file.Name,
                    FileSizeBytes = file.Length,
                    Managed = managed,
                    Overwrite = overwrite,
                    PublishWorkflows = publishWorkflows
                };
                writer.WriteSuccess(output);
            }
            else
            {
                Console.Error.WriteLine($"Import started. Job ID: {importJobId}");
                Console.Error.WriteLine();
                Console.Error.WriteLine("To monitor progress:");
                Console.Error.WriteLine($"  ppds import-jobs wait {importJobId}");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"importing solution from '{file.Name}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    /// <summary>
    /// What the import does to local changes. Dataverse keeps them only for a managed solution; an unmanaged one replaces
    /// the components it contains.
    /// </summary>
    private static string DescribeOverwrite(bool? managed, bool overwrite) => managed switch
    {
        true when overwrite => "Managed solution: unmanaged customizations of its components in the target are replaced",
        true => "Managed solution: unmanaged customizations in the target are kept (use --overwrite to replace them)",
        false => "Unmanaged solution: its components replace those in the target, with or without --overwrite",
        null => $"Replacing unmanaged customizations: {(overwrite ? "requested" : "not requested")} (--overwrite)"
    };

    #region Output Models

    private sealed class ImportOutput
    {
        [JsonPropertyName("importJobId")]
        public Guid ImportJobId { get; set; }

        [JsonPropertyName("fileName")]
        public string FileName { get; set; } = string.Empty;

        [JsonPropertyName("fileSizeBytes")]
        public long FileSizeBytes { get; set; }

        /// <summary>Whether the file holds a managed solution; null when it could not be read.</summary>
        [JsonPropertyName("managed")]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public bool? Managed { get; set; }

        /// <summary>What was requested. An unmanaged solution replaces local changes whatever this says.</summary>
        [JsonPropertyName("overwrite")]
        public bool Overwrite { get; set; }

        /// <summary>What was requested, not the state of the workflows.</summary>
        [JsonPropertyName("publishWorkflows")]
        public bool PublishWorkflows { get; set; }
    }

    #endregion
}
