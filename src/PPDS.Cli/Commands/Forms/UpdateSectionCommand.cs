using System.CommandLine;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Forms;

namespace PPDS.Cli.Commands.Forms;

/// <summary>
/// Update properties of an existing section on a Main form.
/// </summary>
public static class UpdateSectionCommand
{
    public static Command Create()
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

        var sectionOption = RecordIdValues.IdOrName(new Option<string>("--section")
        {
            Description = "Current label or name of the section to update",
            Required = true
        });

        var labelOption = new Option<string?>("--label")
        {
            Description = "New label for the section (renames the section)"
        };

        var showLabelOption = new Option<bool?>("--show-label")
        {
            Description = "Show the section label"
        };

        var columnsOption = new Option<int?>("--columns")
        {
            Description = "Number of columns (1 to 4)"
        };

        var visibleOption = new Option<bool?>("--visible")
        {
            Description = "Whether the section is visible"
        };

        var availableOnPhoneOption = new Option<bool?>("--available-on-phone")
        {
            Description = "Whether the section is available on phone"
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

        var command = new Command("update-section", "Update properties of an existing section on a Main form")
        {
            entityOption,
            formOption,
            sectionOption,
            labelOption,
            showLabelOption,
            columnsOption,
            visibleOption,
            availableOnPhoneOption,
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
            var section = parseResult.GetValue(sectionOption)!;
            var label = parseResult.GetValue(labelOption);
            var showLabel = parseResult.GetValue(showLabelOption);
            var columns = parseResult.GetValue(columnsOption);
            var visible = parseResult.GetValue(visibleOption);
            var availableOnPhone = parseResult.GetValue(availableOnPhoneOption);
            var publish = parseResult.GetValue(publishOption);
            var solution = parseResult.GetValue(solutionOption);
            var profile = parseResult.GetValue(FormsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(FormsCommandGroup.EnvironmentOption);
            var confirmEnvironment = parseResult.GetValue(FormsCommandGroup.ConfirmEnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(entity, form, section, label, showLabel, columns, visible,
                availableOnPhone, publish, solution, profile, environment, confirmEnvironment, globalOptions, cancellationToken);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string entity,
        string form,
        string section,
        string? label,
        bool? showLabel,
        int? columns,
        bool? visible,
        bool? availableOnPhone,
        bool publish,
        string? solution,
        string? profile,
        string? environment,
        string? confirmEnvironment,
        GlobalOptionValues globalOptions,
        CancellationToken ct)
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
                ct);

            await FormsCommandGroup.ConfirmEnvironmentAsync(serviceProvider, confirmEnvironment, ct);
            var formService = serviceProvider.GetRequiredService<IFormService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var request = new UpdateSectionRequest(
                entity,
                form,
                SectionLabel: section,
                NewLabel: label,
                ShowLabel: showLabel,
                Columns: columns,
                Visible: visible,
                AvailableOnPhone: availableOnPhone,
                SolutionUniqueName: solution,
                Publish: publish);

            var warnings = new FormWarnings();
            await formService.UpdateSectionAsync(request, warnings, ct);

            if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(new UpdateSectionResult
                {
                    Section = section,
                    Message = "Section updated.",
                    Warnings = warnings.ForJson
                });
            }
            else
            {
                Console.Error.WriteLine($"Section '{section}' updated.");
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: "updating section", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models

    private sealed class UpdateSectionResult
    {
        [JsonPropertyName("section")]
        public string Section { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("warnings")]
        public IReadOnlyList<string>? Warnings { get; set; }
    }

    #endregion
}
