using System;
using System.IO;
using System.Threading.Tasks;
using PPDS.Auth.Profiles;

namespace PPDS.Auth.Credentials;

/// <summary>
/// Manages token cache operations including clearing cached credentials.
/// </summary>
public static class TokenCacheManager
{
    /// <summary>
    /// Removes the saved sign-in tokens: the token cache file and, on macOS and Linux, the entry in the Keychain or keyring.
    /// </summary>
    /// <param name="tokenCachePath">
    /// Optional path to the token cache file. If null, uses the default path. With any other path only that file is
    /// deleted, because the Keychain or keyring entry belongs to the user and not to a folder.
    /// </param>
    /// <exception cref="AuthenticationException">The Keychain or keyring could not be cleared, so tokens may be left in it.</exception>
    public static Task ClearAllCachesAsync(string? tokenCachePath = null)
    {
        Clear(tokenCachePath, ProfilePaths.TokenCacheFile, MsalClientBuilder.ClearSystemStore);
        return Task.CompletedTask;
    }

    internal static void Clear(string? tokenCachePath, string defaultPath, Action clearSystemStore)
    {
        var path = tokenCachePath ?? defaultPath;
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (Path.GetFullPath(path) == Path.GetFullPath(defaultPath))
        {
            clearSystemStore();
        }
    }
}
