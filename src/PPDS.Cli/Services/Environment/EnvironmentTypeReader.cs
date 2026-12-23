using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using PPDS.Auth.Discovery;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Environment;

/// <summary>Reads the type that Microsoft gives an environment.</summary>
public interface IEnvironmentTypeReader
{
    /// <summary>
    /// The type as Microsoft names it (Production, Sandbox, Developer, Trial, Default, Teams and so on), or null when it
    /// could not be read. A refused sign-in is thrown: the write that asks could not sign in either.
    /// </summary>
    Task<string?> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Asks the environment itself, over the connection that the write will use. It does not use the type that discovery
/// left in <c>environments.json</c>: an administrator can turn a sandbox into production afterwards, and somebody who
/// only gives addresses never runs discovery.
/// </summary>
internal sealed class DataverseEnvironmentTypeReader : IEnvironmentTypeReader
{
    private readonly Func<CancellationToken, Task<IDataverseConnectionPool?>> _connect;
    private readonly ILogger? _logger;

    /// <param name="connect">Gives the connection pool of the environment; called only when the type is needed.</param>
    /// <param name="logger">Gets the reason when the type cannot be read.</param>
    public DataverseEnvironmentTypeReader(
        Func<CancellationToken, Task<IDataverseConnectionPool?>> connect, ILogger? logger = null)
    {
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (await _connect(cancellationToken).ConfigureAwait(false) is not { } pool)
                return null;
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = await client.ExecuteAsync(new RetrieveCurrentOrganizationRequest(), cancellationToken).ConfigureAwait(false);
            return response is RetrieveCurrentOrganizationResponse { Detail: { } organization }
                ? new DiscoveredEnvironment { OrganizationType = (int)organization.OrganizationType }.EnvironmentType
                : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ExceptionMapper.FindSignInRefusal(ex) is null)
        {
            // Not knowing is an answer: the caller treats the environment as Production.
            _logger?.LogDebug(ex, "Could not read the type of the environment");
            return null;
        }
    }
}
