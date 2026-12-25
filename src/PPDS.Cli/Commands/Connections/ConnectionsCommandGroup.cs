using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;

namespace PPDS.Cli.Commands.Connections;

/// <summary>
/// Command group for Power Platform connection operations.
/// </summary>
/// <remarks>
/// Connections are managed through the Power Apps Admin API, not Dataverse.
/// This command group queries the Power Apps API to list and get connection details.
/// </remarks>
public static class ConnectionsCommandGroup
{
    /// <summary>Shared profile option.</summary>
    public static readonly Option<string?> ProfileOption = new("--profile", "-p")
    {
        Description = "Authentication profile name"
    };

    /// <summary>Shared environment option.</summary>
    public static readonly Option<string?> EnvironmentOption = new("--environment", "-e", "-env")
    {
        Description = "Environment URL override"
    };

    /// <summary>
    /// Creates the connections command group.
    /// </summary>
    public static Command Create()
    {
        var command = new Command("connections", "Manage Power Platform connections (Power Apps Admin API)");

        command.Subcommands.Add(ListCommand.Create());
        command.Subcommands.Add(GetCommand.Create());

        return command;
    }

    /// <summary>Connects for a connections command. A sign-in that cannot look the environment up gets the same message
    /// here, for an environment's name, as the connection service gives for its address.</summary>
    internal static async Task<ServiceProvider> ConnectAsync(
        string? profile, string? environment, GlobalOptionValues globalOptions, CancellationToken cancellationToken)
    {
        try
        {
            return await ProfileServiceFactory.CreateFromProfilesAsync(
                profile,
                environment,
                globalOptions.Verbose,
                globalOptions.Debug,
                ProfileServiceFactory.DefaultDeviceCodeCallback,
                cancellationToken);
        }
        catch (EnvironmentLookupNotSupportedException ex) when (ConnectionSignIn.LimitOf(ex.Profile) is { } limit)
        {
            throw new PpdsException(ErrorCodes.Operation.NotSupported, $"{limit} {ConnectionSignIn.NextStep}", ex);
        }
    }
}
