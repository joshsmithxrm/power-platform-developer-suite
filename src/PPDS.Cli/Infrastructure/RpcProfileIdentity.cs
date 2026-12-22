using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Infrastructure;

/// <summary>Opaque, non-secret identity binding for concurrent daemon requests.</summary>
internal static class RpcProfileIdentity
{
    private const int IdentityLength = 64;

    internal static string Create(AuthProfile profile)
    {
        // Never hash credentials or tokens. Name/index are intentionally excluded:
        // reordering and renaming must not select a different authenticated identity.
        var fields = new[]
        {
            profile.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            profile.AuthMethod.ToString(), profile.Cloud.ToString(),
            profile.TenantId, profile.Username, profile.ObjectId, profile.ApplicationId,
            profile.Puid, profile.HomeAccountId, profile.Authority
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))))
            .ToLowerInvariant();
    }

    /// <summary>
    /// Whether <paramref name="profile"/> has <paramref name="identity"/> exactly, or <paramref name="identity"/> was
    /// taken while the profile had no HomeAccountId and the one it has now is the profile's own account's.
    /// </summary>
    /// <remarks>
    /// Signing in records a HomeAccountId on the profile (any process can do it, and the profile store reads the file
    /// on every load), so an identity taken before that must still lead to the profile. But sign-in records whatever
    /// account it got, so a recorded id counts as the same account only with evidence: it must begin with the
    /// profile's own ObjectId followed by a dot (MSAL's <c>objectId.tenantId</c> form). A profile without an ObjectId
    /// (for example one written by an older version) or a guest account, whose home ObjectId differs from the
    /// ObjectId in the profile, is refused: the user reconnects (opens a new tab, runs again). Every other identity
    /// field must be unchanged, and an identity taken with a HomeAccountId never matches another one.
    /// </remarks>
    internal static bool Matches(AuthProfile profile, string identity)
        => AcceptedIdentities(profile).Contains(identity, StringComparer.OrdinalIgnoreCase);

    // The first identity is current. The optional second identity is its proven predecessor.
    internal static IEnumerable<string> AcceptedIdentities(AuthProfile profile)
    {
        yield return Create(profile);
        if (HomeAccountIdIsTheProfilesAccount(profile))
        {
            var beforeSignIn = profile.Clone();
            beforeSignIn.HomeAccountId = null;
            yield return Create(beforeSignIn);
        }
    }

    /// <summary>Whether the profile's HomeAccountId is set and begins with the profile's own ObjectId and a dot.</summary>
    private static bool HomeAccountIdIsTheProfilesAccount(AuthProfile profile) =>
        !string.IsNullOrEmpty(profile.HomeAccountId)
        && !string.IsNullOrWhiteSpace(profile.ObjectId)
        && profile.HomeAccountId.StartsWith(profile.ObjectId + ".", StringComparison.OrdinalIgnoreCase);

    internal static AuthProfile ResolveSnapshot(ProfileCollection collection, string identity)
    {
        if (identity.Length != IdentityLength || identity.Any(c => !Uri.IsHexDigit(c)))
            throw new RpcException(ErrorCodes.Validation.InvalidArguments, "Invalid profile identity. Resolve the profile again before running.");

        var matches = collection.All.Select(profile => profile.Clone())
            .Where(profile => Matches(profile, identity))
            .Take(2).ToArray();
        if (matches.Length == 0)
            throw new RpcException(ErrorCodes.Auth.ProfileNotFound, "The captured profile was removed or its authentication identity changed. Start a new run.");
        if (matches.Length != 1)
            throw new RpcException(ErrorCodes.Validation.InvalidArguments, "The captured profile identity is ambiguous. Resolve the duplicate profiles before running.");
        return matches[0];
    }

    /// <summary>
    /// The profile a request names: by name or index, or exactly the one the caller was shown, as
    /// <c>&lt;name or [N]&gt;#&lt;identity&gt;</c> with the identity from <c>auth/list</c>. An index or a name can meanwhile
    /// belong to another profile (#2156). The identity cannot, so with it only the identity counts and the text before
    /// it only names the profile in a message.
    /// </summary>
    /// <returns>The collection's own profile, or null when no profile has the name or index.</returns>
    /// <exception cref="RpcException">The profile that was shown is gone or signs in as another account.</exception>
    internal static AuthProfile? Resolve(ProfileCollection collection, string selector)
    {
        var (label, identity) = Split(selector);
        if (identity is null)
            return collection.GetByNameOrIndex(selector);

        var matches = collection.All.Where(profile => Matches(profile, identity)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new RpcException(ErrorCodes.Profile.ChangedElsewhere,
                $"Two saved profiles are the same as '{label}', so nothing was done. Delete one of them with 'ppds auth delete --index'.");
        return matches.Length == 1
            ? matches[0]
            : throw new RpcException(ErrorCodes.Profile.ChangedElsewhere,
                $"Profile '{label}' was removed, or its sign-in changed, after it was shown here, so nothing was done. " +
                "Refresh the profile list, then choose the profile again.");
    }

    /// <summary>The name or <c>[N]</c> part of a selector, for messages.</summary>
    internal static string Label(string selector) => Split(selector).Label;

    private static (string Label, string? Identity) Split(string selector)
    {
        var separator = selector.Length - IdentityLength - 1;
        return separator > 0 && selector[separator] == '#' && selector.Skip(separator + 1).All(Uri.IsHexDigit)
            ? (selector[..separator], selector[(separator + 1)..])
            : (selector, null);
    }
}
