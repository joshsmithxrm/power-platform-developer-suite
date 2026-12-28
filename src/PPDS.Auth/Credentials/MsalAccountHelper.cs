using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using PPDS.Auth.Profiles;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>The account a sign-in must use: what a profile records of it, or the account that signed in just now.</summary>
internal sealed record ExpectedAccount(string? HomeAccountId, string? TenantId, string? Username, string? ObjectId = null)
{
    internal static ExpectedAccount Of(AuthProfile profile)
        => new(profile.HomeAccountId, profile.TenantId, profile.Username, profile.ObjectId);

    /// <summary>The account of <paramref name="signedIn"/>, or this one before the first sign-in.</summary>
    internal ExpectedAccount Or(AuthenticationResult? signedIn) => signedIn?.Account is { } account
        ? new(account.HomeAccountId?.Identifier, TenantId, account.Username, signedIn.UniqueId)
        : this;

    /// <summary>Whether it is known who the account belongs to. A HomeAccountId does not tell: earlier versions could record another account's (#2155).</summary>
    internal bool IsNamed => !string.IsNullOrWhiteSpace(Username) || !string.IsNullOrWhiteSpace(ObjectId);

    /// <summary>
    /// Whether <paramref name="account"/> is this one. The object ID decides when it can, because a user can be renamed
    /// and the old name can go to someone else.
    /// </summary>
    /// <param name="account">The account that MSAL found or signed in.</param>
    /// <param name="signedIn">The result of the sign-in, when there was one just now.</param>
    internal bool Matches(IAccount? account, AuthenticationResult? signedIn = null)
        => HasObjectId(account, signedIn) ?? HasUsername(account);

    /// <summary>
    /// Whether the account has this object ID. A guest has one object ID in the home tenant and another in each tenant
    /// that invited them. So any of them can confirm the user, but only the one in the profile's tenant can rule the
    /// user out. Null when that one is not known.
    /// </summary>
    internal bool? HasObjectId(IAccount? account, AuthenticationResult? signedIn = null)
    {
        if (string.IsNullOrWhiteSpace(ObjectId))
            return null;

        var known = (account?.GetTenantProfiles() ?? [])
            .Select(tenant => (Tenant: (string?)tenant.TenantId, Id: (string?)tenant.Oid))
            .Append((Tenant: account?.HomeAccountId?.TenantId, Id: account?.HomeAccountId?.ObjectId))
            .Append((Tenant: signedIn?.TenantId, Id: signedIn?.UniqueId))
            .Where(id => !string.IsNullOrWhiteSpace(id.Id))
            .ToList();
        return known.Any(id => Same(ObjectId, id.Id)) ? true
            : known.Any(id => Same(TenantId, id.Tenant)) ? false
            : null;
    }

    internal bool HasUsername(IAccount? account) => Same(Username, account?.Username);

    private static bool Same(string? expected, string? actual)
        => !string.IsNullOrWhiteSpace(expected) && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Helper class for MSAL account lookup operations.
/// Provides consistent account selection logic across credential providers.
/// </summary>
internal static class MsalAccountHelper
{
    internal const string WrongAccountCode = "Auth.WrongAccount";

    /// <summary>
    /// Finds the cached account of a profile. It is never another account: when the profile names its user, only that
    /// user's account counts, and otherwise only the single account of the tenant.
    /// </summary>
    /// <param name="msalClient">The MSAL public client application.</param>
    /// <param name="expected">The account to find.</param>
    /// <returns>The matching account, or null if no match found (forces re-authentication).</returns>
    internal static async Task<IAccount?> FindAccountAsync(IPublicClientApplication msalClient, ExpectedAccount expected)
    {
        AuthDebugLog.WriteLine($"FindAccountAsync: homeAccountId={!string.IsNullOrEmpty(expected.HomeAccountId)}, tenantId={!string.IsNullOrEmpty(expected.TenantId)}, named={expected.IsNamed}");

        // Best case: we have the exact account identifier stored
        if (!string.IsNullOrEmpty(expected.HomeAccountId))
        {
            var account = await msalClient.GetAccountAsync(expected.HomeAccountId).ConfigureAwait(false);
            if (account != null && (!expected.IsNamed || expected.Matches(account)))
            {
                AuthDebugLog.WriteLine($"  SUCCESS: Found account by HomeAccountId (upn={LogIdentityHelper.HashIdentifier(account.Username)})");
                return account;
            }
            AuthDebugLog.WriteLine(account == null
                ? "  HomeAccountId lookup returned null - account not in cache"
                : "  The recorded HomeAccountId is another user's account - ignored");
        }

        var accounts = (await msalClient.GetAccountsAsync().ConfigureAwait(false)).ToList();
        AuthDebugLog.WriteLine($"  Account cache contains {accounts.Count} account(s)");

        var candidates = expected.IsNamed
            ? accounts.Where(account => expected.Matches(account)).ToList()
            : accounts.Where(InTenant).ToList();
        var found = expected.IsNamed
            ? candidates.OrderByDescending(account => expected.HasObjectId(account) == true).ThenByDescending(InTenant).FirstOrDefault()
            : candidates.Count == 1 ? candidates[0] : null;

        // Null forces a new sign-in. Never silently use an account that may be another user's.
        AuthDebugLog.WriteLine(found == null
            ? $"  FAIL: {candidates.Count} candidate(s), none certain - returning null (will force re-auth)"
            : $"  SUCCESS: Found account (upn={LogIdentityHelper.HashIdentifier(found.Username)})");
        return found;

        bool InTenant(IAccount account) => !string.IsNullOrEmpty(expected.TenantId)
            && string.Equals(account.HomeAccountId?.TenantId, expected.TenantId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Refuses the result of an interactive sign-in when the user chose another account than the profile's. Call it
    /// before the result is kept, so that neither its token nor its HomeAccountId is used (#2155).
    /// </summary>
    /// <exception cref="AuthenticationException">Another account signed in.</exception>
    internal static AuthenticationResult RequireAccount(AuthenticationResult result, ExpectedAccount expected)
    {
        if (!expected.IsNamed || expected.Matches(result.Account, result))
            return result;

        // This can end a command that already did something, so the message speaks only of the account.
        var signedIn = $"You signed in as '{result.Account?.Username}', but the profile is for ";
        var exception = new AuthenticationException(expected.HasUsername(result.Account)
                ? signedIn + "another user, who had that name before, so this account was not used. " +
                    "To use it, create a profile for it with 'ppds auth create'."
                : signedIn + $"'{(string.IsNullOrWhiteSpace(expected.Username) ? expected.ObjectId : expected.Username)}', so this account was not used. " +
                    "Try again and choose the profile's account. To use this one, create a profile for it with 'ppds auth create'.",
            WrongAccountCode);
        exception.Data[InteractiveSignInGuard.NoRetryKey] = WrongAccountCode;
        throw exception;
    }
}
