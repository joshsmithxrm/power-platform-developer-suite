using System.CommandLine;
using PPDS.Cli.Infrastructure.InputRules;

namespace PPDS.Cli.Commands.Roles;

/// <summary>
/// Command group for role operations.
/// </summary>
public static class RolesCommandGroup
{
    /// <summary>
    /// Shared profile option for all role commands.
    /// </summary>
    public static readonly Option<string?> ProfileOption = new("--profile", "-p")
    {
        Description = "Authentication profile to use"
    };

    /// <summary>
    /// Shared environment option for all role commands.
    /// </summary>
    public static readonly Option<string?> EnvironmentOption = new("--environment", "-e", "-env")
    {
        Description = "Target environment (name, URL, or ID)"
    };

    /// <summary>
    /// Business unit (name or ID) that narrows a role name, for the commands that take one role.
    /// </summary>
    public static readonly Option<string?> BusinessUnitOption = RecordIdValues.IdOrName(new Option<string?>("--business-unit")
    {
        Description = "Business unit (name or ID) of the role, when the role is given by name"
    });

    /// <summary>
    /// Creates the roles command group.
    /// </summary>
    public static Command Create()
    {
        var command = new Command("roles", "Manage security roles")
        {
            ListCommand.Create(),
            ShowCommand.Create(),
            AssignCommand.Create(),
            RemoveCommand.Create()
        };

        return command;
    }
}
