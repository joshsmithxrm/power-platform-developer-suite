using System;

namespace PPDS.Internal;

/// <summary>
/// The rule that PPDS reaches an environment over https. The access token goes with every request, so an http address
/// is used as https. Loopback addresses stay as they are: nothing leaves the computer.
/// </summary>
/// <remarks>
/// Compiled into PPDS.Auth and PPDS.Dataverse from one source file. Every connection string for the Dataverse SDK is
/// built with it.
/// </remarks>
internal static class HttpsAddress
{
    /// <summary>The address with https in place of http. Any other value comes back unchanged, also one that is no address.</summary>
    internal static string Secure(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || uri.IsLoopback)
            return address;

        // Port 80 is the http default; any other port was chosen, so it stays.
        var secured = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = uri.Port == 80 ? -1 : uri.Port }.Uri.AbsoluteUri;
        return address.TrimEnd().EndsWith('/') ? secured : secured.TrimEnd('/');
    }
}
