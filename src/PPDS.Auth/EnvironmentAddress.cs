using System;
using System.Collections.Concurrent;
using PPDS.Internal;

namespace PPDS.Auth;

/// <summary>
/// Makes sure that PPDS reaches an environment over https. The access token goes with every request, so an http
/// address is used as https. Loopback addresses stay as they are: nothing leaves the computer.
/// </summary>
public static class EnvironmentAddress
{
    private static readonly ConcurrentDictionary<string, bool> Announced = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The address with https in place of http. Any other value comes back unchanged, also one that is no address, so
    /// the caller's own check still decides about it. Use it wherever addresses are compared or connected to.
    /// </summary>
    /// <param name="address">The address as typed or saved.</param>
    public static string Secure(string address) => HttpsAddress.Secure(address);

    /// <summary>
    /// <see cref="Secure"/> for an address that the user gave, with a notice through <see cref="AuthenticationOutput"/>
    /// when it was changed. Each address is announced once per process.
    /// </summary>
    /// <param name="address">The address as the user gave it.</param>
    public static string Accept(string address)
    {
        var secured = Secure(address);
        if (!string.Equals(secured, address, StringComparison.Ordinal))
            Announce(secured, $"PPDS uses {secured.TrimEnd('/')} instead of the http address, because http is not encrypted.");
        return secured;
    }

    /// <summary>Says so when the environment was saved with an http address. <see cref="Profiles.EnvironmentInfo"/> already gives https.</summary>
    /// <param name="environment">The saved environment of a profile; null when it has none.</param>
    /// <param name="profile">The name of the profile, for the notice.</param>
    public static void AnnounceSaved(Profiles.EnvironmentInfo? environment, string profile)
    {
        if (environment is { SavedWithHttp: true })
            Announce(environment.Url, $"The environment of profile '{profile}' is saved with an http address. PPDS uses {environment.Url.TrimEnd('/')} instead, because http is not encrypted.");
    }

    private static void Announce(string address, string message)
    {
        if (Announced.TryAdd(address.TrimEnd('/'), true))
            AuthenticationOutput.WriteLine(message);
    }

    /// <summary>Forgets what was announced, so that a test sees the notice again.</summary>
    internal static void ResetAnnounced() => Announced.Clear();
}
