namespace PPDS.Cli.Services.Profile;

/// <summary>
/// The outcome of <see cref="IProfileService.ClearAllAsync"/>. The profiles are gone in every case.
/// </summary>
/// <param name="HadProfiles">Whether there were profiles.</param>
/// <param name="HadTokenCache">Whether there was a token cache file. It exists also when the tokens are in the Keychain or keyring.</param>
/// <param name="TokenCacheError">Why saved sign-in tokens may be left. Null when none are.</param>
/// <param name="CredentialStoreError">Why stored credentials may be left. Null when none are.</param>
public sealed record ClearAllResult(
    bool HadProfiles,
    bool HadTokenCache,
    Exception? TokenCacheError,
    Exception? CredentialStoreError);
