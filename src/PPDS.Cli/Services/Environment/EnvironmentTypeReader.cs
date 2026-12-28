using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk.Organization;
using PPDS.Auth.Discovery;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Services.Environment;

/// <summary>What an environment says about itself.</summary>
/// <param name="Type">
/// The type as Microsoft names it: Production, Sandbox, Developer, Trial, Default, Teams and so on.
/// </param>
/// <param name="Addresses">
/// All its addresses. It answers at more than one, such as <c>org.crm.dynamics.com</c> and
/// <c>org.api.crm.dynamics.com</c>, and the user may have saved a type under another one than the write names.
/// </param>
public sealed record ReportedEnvironment(string Type, IReadOnlyList<string> Addresses);

/// <summary>Reads the type that Microsoft gives an environment.</summary>
public interface IEnvironmentTypeReader
{
    /// <summary>
    /// The type and addresses of the environment, or null when they could not be read. A refused sign-in
    /// and a connection that could not be made are thrown: the write that asks would end the same way.
    /// </summary>
    Task<ReportedEnvironment?> ReadAsync(CancellationToken cancellationToken = default);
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
    public async Task<ReportedEnvironment?> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (await _connect(cancellationToken).ConfigureAwait(false) is not { } pool)
                return null;
            await using var client = await pool.GetClientAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var response = await client.ExecuteAsync(new RetrieveCurrentOrganizationRequest(), cancellationToken).ConfigureAwait(false);
            // Without its own address, nobody can tell whether the user saved a type for it, so the type must not count.
            if (response is not RetrieveCurrentOrganizationResponse { Detail: { } organization }
                || organization.Endpoints is not { } endpoints
                || !endpoints.TryGetValue(EndpointType.WebApplication, out var address)
                || !Uri.TryCreate(address, UriKind.Absolute, out _))
                return null;
            return new ReportedEnvironment(
                new DiscoveredEnvironment { OrganizationType = (int)organization.OrganizationType }.EnvironmentType,
                [.. endpoints.Values]);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is not DataverseConnectionException && ExceptionMapper.FindSignInRefusal(ex) is null)
        {
            // Not knowing is an answer: the caller treats the environment as Production.
            _logger?.LogDebug(ex, "Could not read the type of the environment");
            return null;
        }
    }
}
