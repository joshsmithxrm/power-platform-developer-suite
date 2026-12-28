using System.Text.RegularExpressions;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Auth;
using PPDS.Cli.Services;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Infrastructure;

/// <summary>
/// Result of resolving an environment identifier.
/// </summary>
public sealed class ResolvedEnvironment
{
    /// <summary>
    /// Gets the environment URL.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>
    /// Gets the environment display name.
    /// </summary>
    public required string DisplayName { get; init; }

    /// <summary>
    /// Gets the environment unique name.
    /// </summary>
    public string? UniqueName { get; init; }

    /// <summary>
    /// Gets the Power Platform environment ID.
    /// Required for Power Apps Admin API operations.
    /// </summary>
    public string? EnvironmentId { get; init; }
}

/// <summary>
/// Helper for resolving environment identifiers (name, ID, or URL) to URLs.
/// </summary>
public static class EnvironmentResolverHelper
{
    // A complete Dataverse host in any cloud. It matches the whole value, so no other host can contain it.
    private static readonly Regex DataverseHost = new(
        @"^[a-z0-9-]+(\.api)?\.crm[0-9]*\.(dynamics\.com|dynamics\.cn|microsoftdynamics\.us|appsplatform\.us)\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The https address of a Dataverse host typed without a scheme, for a profile that cannot use Global Discovery, such
    /// as a service principal: a complete host needs no lookup. Any other value comes back unchanged.
    /// </summary>
    internal static string HostToUrl(AuthProfile profile, string environmentIdentifier)
    {
        var host = environmentIdentifier.Trim().TrimEnd('/');
        return !GlobalDiscoveryService.SupportsGlobalDiscovery(profile.AuthMethod) && DataverseHost.IsMatch(host)
            ? "https://" + host
            : environmentIdentifier;
    }

    /// <summary>
    /// Resolves an environment identifier to a URL using the profile's discovered environments.
    /// </summary>
    /// <param name="profile">The authentication profile to use for discovery.</param>
    /// <param name="environmentIdentifier">The environment identifier (name, ID, or URL).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved environment information.</returns>
    /// <exception cref="PpdsException">
    /// If the identifier names no discovered environment exactly (<c>Connection.EnvironmentNotFound</c>) or more
    /// than one (<c>Connection.AmbiguousEnvironment</c>).
    /// </exception>
    public static async Task<ResolvedEnvironment> ResolveAsync(
        AuthProfile profile,
        string environmentIdentifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentIdentifier);

        // If it looks like a full URL, use it directly
        if (Uri.TryCreate(environmentIdentifier, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            return new ResolvedEnvironment
            {
                Url = EnvironmentAddress.Accept(environmentIdentifier).TrimEnd('/'),
                DisplayName = uri.Host
            };
        }

        // Otherwise, discover environments and resolve
        using var gds = CreateDiscovery(profile);
        var environments = await gds.DiscoverEnvironmentsAsync(cancellationToken);

        var resolved = ResolveExact(environments, environmentIdentifier, label: null);

        return new ResolvedEnvironment
        {
            Url = resolved.ApiUrl,
            DisplayName = resolved.FriendlyName,
            UniqueName = resolved.UniqueName,
            EnvironmentId = resolved.EnvironmentId
        };
    }

    private static GlobalDiscoveryService CreateDiscovery(AuthProfile profile)
    {
        try
        {
            return GlobalDiscoveryService.FromProfile(profile);
        }
        catch (NotSupportedException ex)
        {
            throw new EnvironmentLookupNotSupportedException(profile, ex);
        }
    }

    /// <summary>
    /// Resolves environments for both source and target, caching discovery results if same profile.
    /// </summary>
    /// <param name="sourceProfile">The source authentication profile.</param>
    /// <param name="targetProfile">The target authentication profile.</param>
    /// <param name="sourceEnvIdentifier">The source environment identifier.</param>
    /// <param name="targetEnvIdentifier">The target environment identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Tuple of resolved source and target environments.</returns>
    public static async Task<(ResolvedEnvironment Source, ResolvedEnvironment Target)> ResolveSourceTargetAsync(
        AuthProfile sourceProfile,
        AuthProfile targetProfile,
        string sourceEnvIdentifier,
        string targetEnvIdentifier,
        CancellationToken cancellationToken = default)
    {
        // Check if both are already URLs (skip discovery entirely)
        var sourceIsUrl = Uri.TryCreate(sourceEnvIdentifier, UriKind.Absolute, out var sourceUri) &&
                          (sourceUri.Scheme == "https" || sourceUri.Scheme == "http");
        var targetIsUrl = Uri.TryCreate(targetEnvIdentifier, UriKind.Absolute, out var targetUri) &&
                          (targetUri.Scheme == "https" || targetUri.Scheme == "http");

        if (sourceIsUrl && targetIsUrl)
        {
            return (
                new ResolvedEnvironment { Url = EnvironmentAddress.Accept(sourceEnvIdentifier).TrimEnd('/'), DisplayName = sourceUri!.Host },
                new ResolvedEnvironment { Url = EnvironmentAddress.Accept(targetEnvIdentifier).TrimEnd('/'), DisplayName = targetUri!.Host }
            );
        }

        // If same profile, share discovery results
        var sameProfile = sourceProfile.Index == targetProfile.Index;

        if (sameProfile)
        {
            using var gds = GlobalDiscoveryService.FromProfile(sourceProfile);
            var environments = await gds.DiscoverEnvironmentsAsync(cancellationToken);

            var sourceResolved = ResolveFromList(environments, sourceEnvIdentifier, "source");
            var targetResolved = ResolveFromList(environments, targetEnvIdentifier, "target");

            return (sourceResolved, targetResolved);
        }

        // Different profiles - resolve separately
        var source = await ResolveAsync(sourceProfile, sourceEnvIdentifier, cancellationToken);
        var target = await ResolveAsync(targetProfile, targetEnvIdentifier, cancellationToken);

        return (source, target);
    }

    private static ResolvedEnvironment ResolveFromList(
        IReadOnlyList<DiscoveredEnvironment> environments,
        string identifier,
        string label)
    {
        // Check if it's already a URL
        if (Uri.TryCreate(identifier, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "https" || uri.Scheme == "http"))
        {
            return new ResolvedEnvironment
            {
                Url = EnvironmentAddress.Accept(identifier).TrimEnd('/'),
                DisplayName = uri.Host
            };
        }

        var resolved = ResolveExact(environments, identifier, label);

        return new ResolvedEnvironment
        {
            Url = resolved.ApiUrl,
            DisplayName = resolved.FriendlyName,
            UniqueName = resolved.UniqueName,
            EnvironmentId = resolved.EnvironmentId
        };
    }

    /// <summary>
    /// Returns the one discovered environment the identifier names exactly, or refuses before anything is sent:
    /// <see cref="ErrorCodes.Connection.EnvironmentNotFound"/> when it names none (part of a name or URL is not
    /// enough), <see cref="ErrorCodes.Connection.AmbiguousEnvironment"/> when it names more than one. Both
    /// messages list the candidates by name and URL.
    /// </summary>
    internal static DiscoveredEnvironment ResolveExact(
        IReadOnlyList<DiscoveredEnvironment> environments,
        string identifier,
        string? label)
    {
        var prefix = label is null ? string.Empty : $"{char.ToUpper(label[0])}{label[1..]} environment: ";
        DiscoveredEnvironment? resolved;
        try
        {
            resolved = EnvironmentResolver.Resolve(environments, identifier);
        }
        catch (AmbiguousMatchException ex)
        {
            throw new PpdsException(ErrorCodes.Connection.AmbiguousEnvironment, prefix + ex.Message, ex);
        }

        return resolved ?? throw new PpdsException(
            ErrorCodes.Connection.EnvironmentNotFound,
            prefix + EnvironmentResolver.DescribeNoMatch(environments, identifier));
    }
}
