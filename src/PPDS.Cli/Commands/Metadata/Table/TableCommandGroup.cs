using Microsoft.Extensions.DependencyInjection;
using System.CommandLine;
using PPDS.Cli.Infrastructure;
using PPDS.Dataverse.Metadata.Authoring;

namespace PPDS.Cli.Commands.Metadata.Table;

/// <summary>
/// Deprecation shim for the 'table' command — delegates to 'entity' canonical commands.
/// </summary>
public static class TableCommandGroup
{
    /// <summary>
    /// Creates the 'table' command group with subcommands (deprecated — use 'entity').
    /// </summary>
    public static Command Create() => Create(null);

    internal static Command Create(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var command = new Command("table", "Create, update, or delete Dataverse tables (deprecated — use 'entity')");

        command.Subcommands.Add(CreateCreateCommand(serviceProviderFactory));
        command.Subcommands.Add(CreateUpdateCommand(serviceProviderFactory));
        command.Subcommands.Add(CreateDeleteCommand(serviceProviderFactory));

        return command;
    }

    internal static Command CreateCreateCommand() => CreateCreateCommand(null);

    internal static Command CreateCreateCommand(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var solutionOption = new Option<string>("--solution", "-s")
        {
            Description = "Solution unique name to add the table to",
            Required = true
        };

        var nameOption = new Option<string>("--name")
        {
            Description = "Schema name for the new table (e.g., new_MyTable)",
            Required = true
        };

        var displayNameOption = new Option<string>("--display-name")
        {
            Description = "Display name of the table",
            Required = true
        };

        var pluralNameOption = new Option<string>("--plural-name")
        {
            Description = "Plural display name of the table",
            Required = true
        };

        var ownershipOption = new Option<string>("--ownership")
        {
            Description = "Ownership type: UserOwned or OrganizationOwned",
            Required = true
        };
        ownershipOption.AcceptOnlyFromAmong("UserOwned", "OrganizationOwned");

        var descriptionOption = new Option<string?>("--description")
        {
            Description = "Description of the table"
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = MetadataDryRunScope.PublisherHelp,
            DefaultValueFactory = _ => false
        };

        var publishOption = new Option<bool>("--publish")
        {
            Description = "Publish the entity after it is created",
            DefaultValueFactory = _ => false
        };

        var command = new Command("create", "Create a new Dataverse table (entity)")
        {
            solutionOption,
            nameOption,
            displayNameOption,
            pluralNameOption,
            ownershipOption,
            descriptionOption,
            dryRunOption,
            publishOption,
            MetadataCommandGroup.ProfileOption,
            MetadataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solution = parseResult.GetValue(solutionOption)!;
            var name = parseResult.GetValue(nameOption)!;
            var displayName = parseResult.GetValue(displayNameOption)!;
            var pluralName = parseResult.GetValue(pluralNameOption)!;
            var ownership = parseResult.GetValue(ownershipOption)!;
            var description = parseResult.GetValue(descriptionOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var publish = parseResult.GetValue(publishOption);
            var profile = parseResult.GetValue(MetadataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(MetadataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            DeprecationWarning.Write("ppds metadata table create", "ppds metadata entity create");
            return await Metadata.EntityCommand.ExecuteCreateAsync(
                solution, name, displayName, pluralName, ownership, description, dryRun, publish,
                profile, environment, globalOptions, cancellationToken, serviceProviderFactory);
        });

        return command;
    }

    internal static Command CreateUpdateCommand() => CreateUpdateCommand(null);

    internal static Command CreateUpdateCommand(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var solutionOption = new Option<string>("--solution", "-s")
        {
            Description = "Solution unique name containing the table",
            Required = true
        };

        var entityOption = new Option<string>("--entity", "-e")
        {
            Description = "Logical name of the entity to update",
            Required = true
        };

        var displayNameOption = new Option<string?>("--display-name")
        {
            Description = "Updated display name (in the organization's base language)"
        };

        var pluralNameOption = new Option<string?>("--plural-name")
        {
            Description = "Updated plural display name (in the organization's base language)"
        };

        var descriptionOption = new Option<string?>("--description")
        {
            Description = "Updated description (in the organization's base language)"
        };

        var iconSmallOption = new Option<string?>("--icon-small")
        {
            Description = "16×16 icon: web resource logical name. Use empty string to clear."
        };

        var iconMediumOption = new Option<string?>("--icon-medium")
        {
            Description = "32×32 icon: web resource logical name. Use empty string to clear."
        };

        var iconVectorOption = new Option<string?>("--icon-vector")
        {
            Description = "SVG vector icon: web resource logical name. Use empty string to clear."
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = MetadataDryRunScope.InputsHelp,
            DefaultValueFactory = _ => false
        };

        var publishOption = new Option<bool>("--publish")
        {
            Description = "Publish the entity after the change",
            DefaultValueFactory = _ => false
        };

        var command = new Command("update", "Update an existing Dataverse table (entity)")
        {
            solutionOption,
            entityOption,
            displayNameOption,
            pluralNameOption,
            descriptionOption,
            iconSmallOption,
            iconMediumOption,
            iconVectorOption,
            dryRunOption,
            publishOption,
            MetadataCommandGroup.ProfileOption,
            MetadataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solution = parseResult.GetValue(solutionOption)!;
            var entity = parseResult.GetValue(entityOption)!;
            var displayName = parseResult.GetValue(displayNameOption);
            var pluralName = parseResult.GetValue(pluralNameOption);
            var description = parseResult.GetValue(descriptionOption);
            var iconSmall = parseResult.GetValue(iconSmallOption);
            var iconMedium = parseResult.GetValue(iconMediumOption);
            var iconVector = parseResult.GetValue(iconVectorOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var publish = parseResult.GetValue(publishOption);
            var profile = parseResult.GetValue(MetadataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(MetadataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            DeprecationWarning.Write("ppds metadata table update", "ppds metadata entity update");
            return await Metadata.EntityCommand.ExecuteUpdateAsync(
                solution, entity, displayName, pluralName, description,
                iconSmall, iconMedium, iconVector, dryRun, publish,
                profile, environment, globalOptions, cancellationToken, serviceProviderFactory);
        });

        return command;
    }

    internal static Command CreateDeleteCommand() => CreateDeleteCommand(null);

    internal static Command CreateDeleteCommand(Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory)
    {
        var solutionOption = new Option<string>("--solution", "-s")
        {
            Description = "Solution unique name containing the table",
            Required = true
        };

        var entityOption = new Option<string>("--entity", "-e")
        {
            Description = "Logical name of the entity to delete",
            Required = true
        };

        var forceOption = new Option<bool>("--force")
        {
            Description = "Skip confirmation prompt",
            DefaultValueFactory = _ => false
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = MetadataDeletePreview.DependenciesHelp,
            DefaultValueFactory = _ => false
        };

        var command = new Command("delete", "Delete a Dataverse table (entity)")
        {
            solutionOption,
            entityOption,
            forceOption,
            dryRunOption,
            MetadataCommandGroup.ProfileOption,
            MetadataCommandGroup.EnvironmentOption,
            EnvironmentConfirmation.Option
        };

        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solution = parseResult.GetValue(solutionOption)!;
            var entity = parseResult.GetValue(entityOption)!;
            var force = parseResult.GetValue(forceOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var profile = parseResult.GetValue(MetadataCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(MetadataCommandGroup.EnvironmentOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            DeprecationWarning.Write("ppds metadata table delete", "ppds metadata entity delete");
            return await Metadata.EntityCommand.ExecuteDeleteAsync(
                solution, entity, force, dryRun,
                profile, environment, globalOptions, cancellationToken, serviceProviderFactory);
        });

        return command;
    }
}
