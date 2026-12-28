using System;
using System.Collections.Generic;
using System.Linq;

namespace PPDS.Auth.Discovery;

/// <summary>
/// Resolves an environment from a collection by various criteria.
/// </summary>
public static class EnvironmentResolver
{
    private const int MaxListed = 10;

    /// <summary>
    /// Resolves an environment by identifier. Only exact matches count (case-insensitive, surrounding spaces
    /// ignored): the organization ID, the full URL (a trailing slash ignored), the host of the URL without a
    /// scheme, the unique name, the URL name or the display name. An identifier that is only part of a name or
    /// URL resolves to nothing, so a command never reaches an environment the user did not name.
    /// </summary>
    /// <param name="environments">The collection of environments to search.</param>
    /// <param name="identifier">The identifier to match (ID, URL, host, unique name, URL name or display name).</param>
    /// <returns>The one environment the identifier names exactly, or null if it names none.</returns>
    /// <exception cref="AmbiguousMatchException">
    /// If the identifier names more than one environment exactly (for example two environments with the same
    /// display name, or one's display name equal to another's unique name). The message lists them by name and URL.
    /// </exception>
    public static DiscoveredEnvironment? Resolve(
        IReadOnlyList<DiscoveredEnvironment> environments,
        string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return null;

        identifier = identifier.Trim();
        var isId = Guid.TryParse(identifier, out var id) && id != Guid.Empty;

        var matches = environments.Where(e =>
            (isId && e.Id == id) ||
            MatchesUrl(e, identifier) ||
            EqualsIgnoreCase(e.UniqueName, identifier) ||
            EqualsIgnoreCase(e.UrlName, identifier) ||
            EqualsIgnoreCase(e.FriendlyName, identifier)).ToList();
        matches = DistinctById(matches);

        if (matches.Count > 1)
        {
            throw new AmbiguousMatchException(
                $"Multiple environments match '{identifier}' exactly:\n" +
                ListByNameAndUrl(matches) +
                "\nName the environment by its full URL.");
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>
    /// Describes why an identifier resolved to no environment, for an error message. Lists the environments whose
    /// name or URL contains the identifier (which an exact identifier is required to select), or, when there are
    /// none, the environments available, each by display name and URL.
    /// </summary>
    /// <param name="environments">The environments that were searched.</param>
    /// <param name="identifier">The identifier that matched no environment exactly.</param>
    /// <returns>A message that starts "Environment '&lt;identifier&gt;' not found."</returns>
    public static string DescribeNoMatch(IReadOnlyList<DiscoveredEnvironment> environments, string identifier)
    {
        ArgumentNullException.ThrowIfNull(environments);
        identifier = identifier?.Trim() ?? string.Empty;

        var notFound = $"Environment '{identifier}' not found.";
        if (environments.Count == 0)
            return $"{notFound} No environments are visible to this profile.";

        var rule = " An environment is selected only by its exact URL, host, unique name, URL name, ID or display name.";
        var near = identifier.Length == 0
            ? new List<DiscoveredEnvironment>()
            : environments.Where(e =>
                ContainsIgnoreCase(e.FriendlyName, identifier) ||
                ContainsIgnoreCase(e.UniqueName, identifier) ||
                ContainsIgnoreCase(e.UrlName, identifier) ||
                ContainsIgnoreCase(e.ApiUrl, identifier) ||
                ContainsIgnoreCase(e.Url, identifier)).ToList();

        return near.Count > 0
            ? $"{notFound}{rule} Near matches (not selected):\n{ListByNameAndUrl(near)}"
            : $"{notFound}{rule} Available:\n{ListByNameAndUrl(environments)}";
    }

    private static bool MatchesUrl(DiscoveredEnvironment environment, string identifier)
    {
        var wanted = EnvironmentAddress.Secure(identifier).TrimEnd('/');
        var hasScheme = wanted.Contains("://", StringComparison.Ordinal);
        foreach (var candidate in new[] { environment.ApiUrl, environment.Url })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var url = candidate.Trim().TrimEnd('/');
            if (string.Equals(url, wanted, StringComparison.OrdinalIgnoreCase))
                return true;

            // A URL typed without its scheme: compare with the whole host, never part of it.
            if (!hasScheme && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                string.Equals(uri.Host, wanted, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool EqualsIgnoreCase(string? value, string identifier)
        => !string.IsNullOrWhiteSpace(value) && string.Equals(value.Trim(), identifier, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsIgnoreCase(string? value, string identifier)
        => !string.IsNullOrEmpty(value) && value.Contains(identifier, StringComparison.OrdinalIgnoreCase);

    // Discovery can list one environment twice: entries with the same organization ID are one environment.
    private static List<DiscoveredEnvironment> DistinctById(IEnumerable<DiscoveredEnvironment> environments)
    {
        var seen = new HashSet<Guid>();
        return environments.Where(e => e.Id == Guid.Empty || seen.Add(e.Id)).ToList();
    }

    private static string ListByNameAndUrl(IReadOnlyList<DiscoveredEnvironment> environments)
    {
        environments = DistinctById(environments);
        var lines = environments.Take(MaxListed).Select(e =>
        {
            var url = !string.IsNullOrWhiteSpace(e.ApiUrl) ? e.ApiUrl : e.Url;
            var name = !string.IsNullOrWhiteSpace(e.FriendlyName) ? e.FriendlyName
                : !string.IsNullOrWhiteSpace(e.UniqueName) ? e.UniqueName
                : "(no name)";
            return string.IsNullOrWhiteSpace(url) ? $"  - {name}" : $"  - {name} ({url})";
        }).ToList();

        if (environments.Count > MaxListed)
            lines.Add($"  … (+{environments.Count - MaxListed} more)");

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Resolves an environment by URL only.
    /// </summary>
    /// <param name="environments">The collection of environments to search.</param>
    /// <param name="url">The URL to match.</param>
    /// <returns>The matching environment, or null if not found.</returns>
    public static DiscoveredEnvironment? ResolveByUrl(
        IReadOnlyList<DiscoveredEnvironment> environments,
        string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        url = url.Trim().TrimEnd('/');

        // Extract the host from the URL if it's a full URL
        string host;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            host = uri.Host.ToLowerInvariant();
        }
        else
        {
            host = url.ToLowerInvariant();
        }

        return environments.FirstOrDefault(e =>
        {
            if (string.IsNullOrWhiteSpace(e.ApiUrl))
                return false;

            if (Uri.TryCreate(e.ApiUrl, UriKind.Absolute, out var envUri))
            {
                return envUri.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        });
    }
}

/// <summary>
/// Exception thrown when multiple environments match a given identifier.
/// For example, when searching by display name and multiple environments have similar names.
/// </summary>
public class AmbiguousMatchException : Exception
{
    /// <summary>
    /// Creates a new AmbiguousMatchException.
    /// </summary>
    /// <param name="message">A message describing which environments matched ambiguously.</param>
    public AmbiguousMatchException(string message) : base(message)
    {
    }
}
