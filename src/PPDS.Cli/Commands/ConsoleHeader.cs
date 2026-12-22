using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;

namespace PPDS.Cli.Commands;

/// <summary>
/// Utility for writing consistent header messages to the console.
/// </summary>
public static class ConsoleHeader
{
    /// <summary>
    /// Writes the "Connected as" header for API commands.
    /// </summary>
    /// <param name="profile">The active auth profile.</param>
    /// <param name="environmentName">Optional environment name to show on a separate "Connected to..." line.</param>
    public static void WriteConnectedAs(AuthProfile profile, string? environmentName = null)
    {
        var identity = GetIdentityDisplay(profile);
        Console.Error.WriteLine($"Connected as {identity}");

        if (!string.IsNullOrEmpty(environmentName))
        {
            Console.Error.WriteLine($"Connected to... {environmentName}");
        }
    }

    /// <summary>
    /// Writes the "Connected as" header using resolved connection info.
    /// Falls back to URL if display name is not available.
    /// </summary>
    /// <param name="connectionInfo">The resolved connection information.</param>
    public static void WriteConnectedAs(ResolvedConnectionInfo connectionInfo)
    {
        var identity = DescribeIdentity(connectionInfo);
        Console.Error.WriteLine($"Connected as {identity}");

        var envDisplay = DescribeTarget(connectionInfo);
        if (!string.IsNullOrEmpty(envDisplay))
        {
            Console.Error.WriteLine($"Connected to... {envDisplay}");
        }
    }

    /// <summary>
    /// Writes the "Connected as" header with a label prefix (e.g., "Source:" or "Target:").
    /// </summary>
    /// <param name="label">The label to prefix (e.g., "Source" or "Target").</param>
    /// <param name="connectionInfo">The resolved connection information.</param>
    public static void WriteConnectedAsLabeled(string label, ResolvedConnectionInfo connectionInfo)
    {
        var identity = DescribeIdentity(connectionInfo);
        Console.Error.WriteLine($"{label}: Connected as {identity}");

        var envDisplay = DescribeTarget(connectionInfo);
        if (!string.IsNullOrEmpty(envDisplay))
        {
            Console.Error.WriteLine($"{new string(' ', label.Length + 2)}Connected to... {envDisplay}");
        }
    }

    private static string DescribeTarget(ResolvedConnectionInfo connection)
    {
        var label = connection.EnvironmentDisplayName;
        if (connection.PoolProfiles.Count == 0)
            return label ?? connection.EnvironmentUrl;

        return string.IsNullOrWhiteSpace(label) || label == connection.EnvironmentUrl
            ? connection.EnvironmentUrl
            : $"{label} ({connection.EnvironmentUrl})";
    }

    private static string DescribeIdentity(ResolvedConnectionInfo connection) =>
        connection.PoolProfiles.Count > 1
            ? $"pool [{string.Join(", ", connection.PoolProfiles.Select(GetIdentityDisplay))}]"
            : GetIdentityDisplay(connection.Profile);

    /// <summary>
    /// Gets the display identity for a profile.
    /// </summary>
    /// <param name="profile">The profile.</param>
    /// <returns>The identity display string.</returns>
    public static string GetIdentityDisplay(AuthProfile profile)
    {
        if (!string.IsNullOrEmpty(profile.Username))
            return profile.Username;

        if (!string.IsNullOrEmpty(profile.ApplicationId))
        {
            if (!string.IsNullOrEmpty(profile.Name))
                return $"{profile.Name} ({profile.ApplicationId})";

            return $"app:{profile.ApplicationId[..Math.Min(8, profile.ApplicationId.Length)]}...";
        }

        return "(unknown)";
    }
}
