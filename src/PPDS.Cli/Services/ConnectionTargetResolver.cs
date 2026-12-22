using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services;

/// <summary>An environment found by discovery: its Dataverse API URL and its Power Platform environment ID.</summary>
/// <param name="ApiUrl">The environment's Dataverse API URL.</param>
/// <param name="EnvironmentId">The Power Platform environment ID, if discovery returned one.</param>
internal sealed record DiscoveredEnvironmentId(string ApiUrl, string? EnvironmentId);

/// <summary>
/// Resolves, on every call, the Power Apps connection service for the environment a request names (#1827).
/// The Power Apps API is addressed by environment ID, so the ID is resolved for the requested URL: the profile's saved
/// ID when the saved environment is that URL, otherwise the single discovered environment with that URL. When neither
/// gives an ID the call is refused with a <see cref="PpdsException"/>; it never falls back to another environment.
/// </summary>
internal sealed class ConnectionTargetResolver
{
    private readonly Func<AuthProfile, CancellationToken, Task<IReadOnlyList<DiscoveredEnvironmentId>>> _discover;
    private readonly Func<AuthProfile, string, ILogger<ConnectionService>, CancellationToken, Task<IConnectionService>> _create;

    /// <summary>Creates a resolver.</summary>
    /// <param name="discover">Lists the environments the profile can discover.</param>
    /// <param name="create">Creates the connection service for a profile and an environment ID.</param>
    public ConnectionTargetResolver(
        Func<AuthProfile, CancellationToken, Task<IReadOnlyList<DiscoveredEnvironmentId>>> discover,
        Func<AuthProfile, string, ILogger<ConnectionService>, CancellationToken, Task<IConnectionService>> create)
    {
        _discover = discover ?? throw new ArgumentNullException(nameof(discover));
        _create = create ?? throw new ArgumentNullException(nameof(create));
    }

    /// <summary>Resolves the connection service for <paramref name="environmentUrl"/>.</summary>
    /// <exception cref="PpdsException">The environment ID cannot be resolved for that URL.</exception>
    public async Task<IConnectionService> ResolveAsync(
        AuthProfile profile, string environmentUrl, ILogger<ConnectionService> logger, CancellationToken cancellationToken)
    {
        var environmentId = await ResolveEnvironmentIdAsync(profile, environmentUrl, cancellationToken).ConfigureAwait(false);
        return await _create(profile, environmentId, logger, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves the Power Platform environment ID of <paramref name="environmentUrl"/>.</summary>
    /// <exception cref="PpdsException">The ID cannot be resolved for that URL.</exception>
    public async Task<string> ResolveEnvironmentIdAsync(AuthProfile profile, string environmentUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentUrl);
        var target = Normalize(environmentUrl);

        var saved = profile.Environment;
        if (saved is not null && !string.IsNullOrWhiteSpace(saved.Url) && Normalize(saved.Url) == target
            && !string.IsNullOrWhiteSpace(saved.EnvironmentId))
        {
            return saved.EnvironmentId;
        }

        IReadOnlyList<DiscoveredEnvironmentId> discovered;
        try
        {
            discovered = await _discover(profile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PpdsException(
                ErrorCodes.Connection.DiscoveryFailed,
                "The Power Platform environment ID of this environment could not be looked up, because environment " +
                "discovery failed for this profile. Its connections cannot be read or checked.",
                ex);
        }

        var matches = discovered.Where(e => !string.IsNullOrWhiteSpace(e.ApiUrl) && Normalize(e.ApiUrl) == target).ToList();
        if (matches.Count > 1)
        {
            throw new PpdsException(
                ErrorCodes.Connection.AmbiguousEnvironment,
                "Environment discovery returned more than one environment with this URL, so its Power Platform " +
                "environment ID is not certain. Its connections cannot be read or checked.");
        }

        var id = matches.Count == 1 ? matches[0].EnvironmentId : null;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new PpdsException(
                ErrorCodes.Connection.EnvironmentNotFound,
                "The Power Platform environment ID of this environment is not known: it is not among the environments " +
                "this profile can discover with an ID. Its connections cannot be read or checked.");
        }

        return id;
    }

    /// <summary>Creates the Power Apps connection service for a profile and an environment ID.</summary>
    public static async Task<IConnectionService> CreateConnectionServiceAsync(
        AuthProfile profile,
        string environmentId,
        ISecureCredentialStore credentialStore,
        ILogger<ConnectionService> logger,
        CancellationToken cancellationToken)
    {
        IPowerPlatformTokenProvider tokenProvider;
        if (profile.AuthMethod == AuthMethod.ClientSecret && !string.IsNullOrEmpty(profile.ApplicationId))
        {
            var stored = await credentialStore.GetAsync(profile.ApplicationId, cancellationToken).ConfigureAwait(false);
            tokenProvider = PowerPlatformTokenProvider.FromProfileWithSecret(profile, stored?.ClientSecret ?? "");
        }
        else
        {
            tokenProvider = PowerPlatformTokenProvider.FromProfile(profile);
        }

        return new ConnectionService(tokenProvider, profile.Cloud, environmentId, logger);
    }

    private static string Normalize(string url) => PPDS.Cli.Services.Environment.EnvironmentConfirmationService.NormalizeUrl(url);
}
