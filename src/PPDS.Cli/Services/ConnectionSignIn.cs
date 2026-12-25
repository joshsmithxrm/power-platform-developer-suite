using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;

namespace PPDS.Cli.Services;

/// <summary>
/// Says why a profile cannot read Power Platform connections. That needs the environment's Power Platform ID, which only
/// environment discovery gives, and discovery answers only a user who signs in with a browser or a device code (#2634).
/// </summary>
internal static class ConnectionSignIn
{
    /// <summary>What a user can do about it.</summary>
    internal const string NextStep =
        "Use a profile that signs in with a browser or a device code: create one with 'ppds auth create --name <profile>', " +
        "then add '--profile <profile> --environment <environment name>'.";

    /// <summary>The limit of the profile's sign-in, or null when it can look up environments.</summary>
    internal static string? LimitOf(AuthProfile profile)
    {
        if (GlobalDiscoveryService.SupportsGlobalDiscovery(profile.AuthMethod))
            return null;

        // A user's password is refused by discovery only. An application is limited in the Connections API as well.
        return profile.AuthMethod == AuthMethod.UsernamePassword
            ? "This profile signs in with a user name and password. That sign-in cannot look up the environment, which is needed to read its connections."
            : "This profile signs in as an application. That sign-in cannot look up the environment or list its connections.";
    }
}

/// <summary>The profile's sign-in cannot look up an environment by its name.</summary>
internal sealed class EnvironmentLookupNotSupportedException(AuthProfile profile, NotSupportedException cause)
    : NotSupportedException(cause.Message, cause)
{
    internal AuthProfile Profile { get; } = profile;
}
