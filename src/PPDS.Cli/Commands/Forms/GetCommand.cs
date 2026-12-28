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
/// Get detailed structure of a specific Dataverse systemform.
/// </summary>
public static class GetCommand
{
    public static Command Create() => Create(null);

    internal static Command Create(
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var entityOption = new Option<string>("--entity")
        {
            Description = "Logical name of the entity",
            Required = true
        };

        var formOption = RecordIdValues.IdOrName(new Option<string>("--form")
        {
            Description = "Name or ID of the form",
            Required = true
        });

        var unpublishedOption = new Option<bool>("--unpublished")
        {
            Description = "Show the unpublished (latest draft) form instead of the published version"
        };

        var rawOption = new Option<bool>("--raw")
        {
            Description = "Write raw formxml to stdout instead of the structured summary"
        };

        var command = new Command("get", "Get the structure of a specific Dataverse systemform")
        {
            entityOption,
            formOption,
            unpublishedOption,
            rawOption,
            FormsCommandGroup.ProfileOption,
            FormsCommandGroup.EnvironmentOption
        };

        var outputOption = OutputFile.AddTo(command, "FormXML", "--raw", result => result.GetValue(rawOption));
        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var entity = parseResult.GetValue(entityOption)!;
            var form = parseResult.GetValue(formOption)!;
            var unpublished = parseResult.GetValue(unpublishedOption);
            var raw = parseResult.GetValue(rawOption);
            var output = parseResult.GetValue(outputOption);
            var profile = parseResult.GetValue(FormsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(FormsCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(entity, form, unpublished, raw, output, profile, environment, globalOptions, cancellationToken, providerFactory);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string entity,
        string form,
        bool unpublished,
        bool raw,
        string? output,
        string? profile,
        string? environment,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>? providerFactory)
    {
        var writer = ServiceFactory.CreateOutputWriter(globalOptions);

        try
        {
            OutputFile.EnsureNew(output);

            await using var serviceProvider = providerFactory is null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken)
                : await providerFactory(profile, environment, globalOptions, cancellationToken);

            var formService = serviceProvider.GetRequiredService<IFormService>();

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();
            }

            var formDetail = await formService.GetAsync(entity, form, unpublished, cancellationToken);

            if (formDetail == null)
            {
                var error = new StructuredError(
                    ErrorCodes.Operation.NotFound,
                    $"Form '{form}' not found for entity '{entity}'.",
                    null,
                    form);
                writer.WriteError(error);
                return ExitCodes.NotFoundError;
            }

            if (output is not null)
            {
                await OutputFile.WriteAsync(output, formDetail.FormXml, writer, cancellationToken);
            }
            else if (raw)
            {
                Console.Write(formDetail.FormXml);
            }
            else if (globalOptions.IsJsonMode)
            {
                writer.WriteSuccess(formDetail);
            }
            else
            {
                var managedLabel = formDetail.IsManaged ? "Managed" : "Unmanaged";
                Console.WriteLine($"Form: {formDetail.Name} ({formDetail.FormTypeName}) [{formDetail.Id}]  {managedLabel}");

                foreach (var tab in formDetail.Tabs)
                {
                    Console.WriteLine($"  Tab: {tab.Label} [{tab.Name}]");

                    foreach (var section in tab.Sections)
                    {
                        Console.WriteLine($"    Section: {section.Label} [{section.Name}]");

                        foreach (var field in section.Fields)
                        {
                            var label = string.IsNullOrEmpty(field.Label) ? "" : $" ({field.Label})";
                            Console.WriteLine($"      {field.LogicalName}{label}");
                        }

                        foreach (var subgrid in section.Subgrids)
                        {
                            Console.WriteLine($"      [SubGrid] {subgrid.Label} [{subgrid.Name}] → {subgrid.TargetEntity}");
                        }
                    }
                }
            }

            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            var error = ExceptionMapper.Map(ex, context: $"getting form '{form}' for entity '{entity}'", debug: globalOptions.Debug);
            writer.WriteError(error);
            return ExceptionMapper.ToExitCode(ex);
        }
    }

    #region Output Models
    // FormDetail is serialized directly — no separate output model needed.
    #endregion
}
