using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Environment;

/// <summary>
/// Finds the ID of the connected environment for a Maker portal link: the one saved with the profile, or else the one
/// that the environment itself reports. A sign-in with environment variables, or <c>--environment</c> with an address,
/// has none saved.
/// </summary>
internal static class EnvironmentIdLookup
{
    /// <summary>Why a Maker portal link cannot be given when the environment ID is not known.</summary>
    internal const string NotKnown =
        "Environment ID is not available, so there is no Maker link: the profile has none saved, and the environment did not report one.";

    /// <summary>The environment ID, or null when neither the profile nor the environment has it.</summary>
    public static async Task<string?> FindAsync(
        ResolvedConnectionInfo connection, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(services);
        return string.IsNullOrEmpty(connection.EnvironmentId)
            ? await ReadAsync(services.GetRequiredService<IDataverseConnectionPool>(), cancellationToken).ConfigureAwait(false)
            : connection.EnvironmentId;
    }

    /// <summary>The environment ID, for a command that cannot do its work without it.</summary>
    /// <exception cref="PpdsException">Neither the profile nor the environment has the ID.</exception>
    public static async Task<string> RequireAsync(
        ResolvedConnectionInfo connection, IServiceProvider services, CancellationToken cancellationToken) =>
        await FindAsync(connection, services, cancellationToken).ConfigureAwait(false)
        ?? throw new PpdsException(ErrorCodes.Validation.RequiredField, NotKnown);

    /// <summary>Asks the environment for its ID. Null when it gives none or cannot be asked; the caller says so.</summary>
    internal static async Task<string?> ReadAsync(IDataverseConnectionPool pool, CancellationToken cancellationToken)
    {
        try
        {
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = await client.ExecuteAsync(new RetrieveCurrentOrganizationRequest(), cancellationToken).ConfigureAwait(false);
            var id = (response as RetrieveCurrentOrganizationResponse)?.Detail?.EnvironmentId;
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The command has its answer already; only the link is missing, and the caller says why.
            return null;
        }
    }
}
