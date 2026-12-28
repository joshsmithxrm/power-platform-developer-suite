using System.CommandLine;
using System.IO;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Forms;

namespace PPDS.Cli.Commands.Forms;

/// <summary>
/// Set the raw form XML for a Dataverse systemform record.
/// </summary>
public static class SetXmlCommand
{
    public static Command Create() => Create(null);

    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var entityOption = new Option<string>("--entity")
        {
            Description = "Entity logical name",
            Required = true
        };

        var formOption = RecordIdValues.IdOrName(new Option<string>("--form")
        {
            Description = "Name or ID of the form",
            Required = true
        });

        var xmlOption = new Option<string>("--xml")
        {
            Description = "Path to the XML file to write. " +
                "Schema validation is applied before writing. " +
                "GUID format is defined by the schema. Instance id and labelid GUIDs must be unique; " +
                "customControl type IDs under controlDescriptions may repeat.",
            Required = true
        };

        var publishOption = new Option<bool>("--publish")
        {
            Description = "Publish all pending customizations for this table after writing",
            DefaultValueFactory = _ => false
        };

        var solutionOption = new Option<string?>("--solution")
        {
            Description = "Solution unique name to associate the change with"
        };

        var command = new Command("set-xml",
            "Write raw form XML to a Dataverse systemform record. Replacing the current document overwrites changes others saved since you exported your copy. " +
            "Schema validation is applied before writing. " +
            "GUID format is defined by the schema. Instance id and labelid GUIDs must be unique; " +
            "customControl type IDs under controlDescriptions may repeat.")
        {
            entityOption,
            formOption,
            xmlOption,
            publishOption,
            solutionOption,
            FormsCommandGroup.ProfileOption,
            FormsCommandGroup.EnvironmentOption,
            FormsCommandGroup.ConfirmEnvironmentOption
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var entity = parseResult.GetValue(entityOption)!;
            var form = parseResult.GetValue(formOption)!;
            var xmlPath = parseResult.GetValue(xmlOption)!;
            var publish = parseResult.GetValue(publishOption);
            var solution = parseResult.GetValue(solutionOption);
            var profile = parseResult.GetValue(FormsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(FormsCommandGroup.EnvironmentOption);
            var confirmEnvironment = parseResult.GetValue(FormsCommandGroup.ConfirmEnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(entity, form, xmlPath, publish, solution, profile, environment, confirmEnvironment, globalOptions, cancellationToken, providerFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string entity,
        string form,
        string xmlPath,
        bool publish,
        string? solution,
        string? profile,
        string? environment,
        string? confirmEnvironment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            if (!File.Exists(xmlPath))
            {
                throw new PpdsException(ErrorCodes.Validation.FileNotFound, $"File not found: {xmlPath}");
            }

            var xml = await TextFile.ReadAsync(xmlPath, cancellationToken);

            await using var serviceProvider = providerFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken)
                : await providerFactory(profile, environment, globalOptions, cancellationToken);

            await FormsCommandGroup.ConfirmEnvironmentAsync(serviceProvider, confirmEnvironment, cancellationToken);
            var formService = serviceProvider.GetRequiredService<IFormService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var request = new SetFormXmlRequest(entity, form, xml, solution, publish);
            var warnings = new FormWarnings();
            await formService.SetFormXmlAsync(request, warnings, cancellationToken);

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new SetXmlResult
                {
                    Entity = entity,
                    Form = form,
                    Message = "Form XML updated successfully.",
                    Warnings = warnings.ForJson
                });
            }
            else
            {
                Console.Error.WriteLine("Form XML updated successfully.");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "setting form XML", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models

    private sealed class SetXmlResult
    {
        [JsonPropertyName("entity")]
        public string Entity { get; set; } = string.Empty;

        [JsonPropertyName("form")]
        public string Form { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("warnings")]
        public IReadOnlyList<string>? Warnings { get; set; }
    }

    #endregion
}
