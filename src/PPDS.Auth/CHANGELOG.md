# Changelog - PPDS.Auth

All notable changes to PPDS.Auth will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [1.2.1] - Unreleased

Will be the first published 1.2.x version. 1.2.0 was tagged but never published to NuGet, so this release also carries the 1.2.0 changes listed below. Upgrading from 1.1.2 gets both.

### Added

- `EnvironmentConfigStore.SaveConfigAsync` overload with a `validate` callback, called with the entry as freshly read from the file and the entry about to be written; if it throws, nothing is written. `EnvironmentConfigStore.UpdateAsync` changes the freshly read collection and writes it when the callback returns true (#1829).
- The AppContext switch `PPDS.BlockInteractiveSignIn`, for test hosts: when a host turns it on, browser and device-code sign-in are refused before they start (an `InvalidOperationException` where the refusal is raised; environment resolution reports it as a failed result). It is off by default and changes nothing unless set; see "Blocking Interactive Sign-In (Test Hosts)" in the package README (#1757).

### Changed

- `EnvironmentConfigStore.SaveConfigAsync` and `RemoveConfigAsync` re-read the file under the store's lock and change only the given fields on the fresh entry. Before, they changed the cached collection and wrote all of it back, so a long-lived store could undo a change another process had saved, such as a raised environment type. Every read of `environments.json` and every read-modify-write of it (save, remove, update, the de-duplication write while reading, `SaveAsync`) now holds a cross-process lock: an exclusive lock on the sibling file `environments.json.lock` (a sharing lock on Windows, an advisory `flock` on Linux and macOS), so two processes can no longer each read the file and the later write undo the other's change. A caller that cannot get the lock within `EnvironmentConfigStore.DefaultLockTimeout` (10 seconds) gets a `TimeoutException` and nothing is read or written; a process that dies holding the lock releases it when the operating system closes its handle, and the lock file is never deleted. The file is written to a temporary file and moved over the old one, so a reader never sees part of a write. `GetConfigAsync` now reads the file every time (it is the lookup every protection decision uses), and the new `ReloadAsync` returns the collection as it is on disk; `LoadAsync` stays cached for display. Not breaking: existing signatures are unchanged; `ReloadAsync` and `DefaultLockTimeout` are additive. No credential, token or profile code changed (#1829). The lock does not hold where .NET file locking is turned off (`DOTNET_SYSTEM_IO_DISABLEFILELOCKING`), on a network share that does not enforce the advisory lock, or across machines that sync the folder.
- `EnvironmentConfig.Type` and `EnvironmentConfig.Protection` are read from JSON by member name only (any case). A number, a numeric string or a list of names fails deserialization with a `JsonException`; before, any integer was accepted, including one that names no member. A value that names no member is not written either (`JsonException`). The same holds for the `QuerySafetySettings` choices `CrossEnvironmentDmlPolicy`, `BypassCustomPlugins` and `DateTimeMode` (#1829).
- `EnvironmentConfigStore` reports a file it cannot read with the new `EnvironmentConfigFileException` (a `JsonException`, code `Validation.EnvironmentConfigInvalid`), whose message names the file by its full path, the entry and the field, lists the accepted values and says to correct that field by hand. The new `EnumMemberName.TryParse` reads an enum by member name only, refusing numbers and lists of names (#1829).
- **Breaking: `EnvironmentResolver.Resolve` matches exactly only.** It returns the environment whose organization ID, full URL (trailing slash ignored), URL host typed without a scheme, unique name, URL name or display name equals the identifier (any case, surrounding spaces ignored). Before, an identifier that was only part of one environment's URL or display name returned that environment (`test` selected `https://contoso-latest.crm.dynamics.com`); now it returns null. An identifier that names more than one environment exactly, including two environments with the same display name (before, the first was returned), throws `AmbiguousMatchException`, whose message lists them by name and URL. The new `EnvironmentResolver.DescribeNoMatch` builds the not-found message, listing the near matches (or the available environments) by name and URL, and `EnvironmentResolutionService` uses it and reports an ambiguous identifier with the new `AuthErrorCodes.EnvironmentAmbiguous`. Signatures are unchanged; the new members are additive. A data-safety fix under docs/VERSIONING.md 3.4: callers that relied on a partial match must pass an exact identifier (#1834).
- Refreshed MSAL and its cache extensions from 4.90.1 to 4.92.0 (#1513), and System.Text.Json from 10.0.9 to 10.0.14 (#1565). `CloudEndpoints.GetAzureCloudInstance` still returns MSAL's `AzureCloudInstance`, now from MSAL 4.92.0; consumers that pin an older MSAL need to allow 4.92.0. Authentication source and public APIs are unchanged.

## [1.2.0] - 2026-11-01 (tagged, not published)

Tagged as `Auth-v1.2.0` but not published to NuGet. These changes first ship in 1.2.1; the 1.2.0 tag is not reused.

### Changed

- Refreshed Microsoft.Extensions dependencies to 10.0.14 and System.IdentityModel.Tokens.Jwt to 8.23.0 (#1501, #1502).
- Updated SourceLink build tooling to 10.0.403 (#1498). Authentication source and public APIs are unchanged; the minor version aligns this coordinated release.

## [1.1.2] - 2026-10-30

### Security

- Update `System.Security.Cryptography.Pkcs` from 10.0.9 to 10.0.13 for [CVE-2026-84008](https://github.com/advisories/GHSA-846f-f764-76mx) and [CVE-2026-70162](https://github.com/advisories/GHSA-2fmv-rv2c-59x7).
- Update `System.Security.Cryptography.Xml` from 8.0.4 to 8.0.5 for [CVE-2026-96960](https://github.com/advisories/GHSA-7hqp-7c5m-4vq6), [CVE-2026-96959](https://github.com/advisories/GHSA-c399-9853-6jmj), [CVE-2026-96958](https://github.com/advisories/GHSA-r955-8q5j-3h83), and [CVE-2026-96222](https://github.com/advisories/GHSA-vrv5-2jg9-4mmr).

### Changed

- Refresh MSAL and its cache extensions to 4.90.1, the Dataverse SDK to 1.2.27, and Microsoft.Extensions dependencies to 10.0.13. SourceLink build tooling is updated to 10.0.401; the authentication API is unchanged.

## [1.1.1] - 2026-09-12

### Security

- **Cryptography dependencies refreshed** — `System.Security.Cryptography.Xml` is pinned to 8.0.4, the first patched 8.x servicing release for the July 2026 high-severity advisories, and `System.Security.Cryptography.Pkcs` is updated to 10.0.9 ([#1288](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1288), [#1402](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1402)).

### Changed

- **Central dependency pins are authoritative again** — removed redundant local overrides so PPDS.Auth follows repository-wide `System.Security.Cryptography.Pkcs` and `Microsoft.Extensions.Logging` servicing updates; Logging is now aligned at 10.0.9 with the rest of the Microsoft.Extensions family ([#1334](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1334), [#1352](https://github.com/joshsmithxrm/power-platform-developer-suite/pull/1352)).

## [1.1.0] - 2026-04-26

### Added
- BAP (Business Application Platform) environment discovery for service principals — environments can now be resolved by friendly name for SPN-authenticated profiles (#99, #956).
- Unit tests for all credential providers (#133, #956).

### Fixed
- Sovereign-cloud Maker Portal and Flow Portal URLs in `CloudEndpoints` — added `GetMakerPortalUrl` and `GetFlowPortalUrl` with per-cloud URL tables (#879, #947).

## [1.0.0] - 2026-04-18

First stable release. Consolidates features developed across the `1.0.0-beta.1` through `1.0.0-beta.8` series. Targets `net8.0`, `net9.0`, `net10.0`.

### Added

- **Credential providers** — `InteractiveBrowserCredentialProvider`, `DeviceCodeCredentialProvider`, `ClientSecretCredentialProvider`, `CertificateFileCredentialProvider`, `CertificateStoreCredentialProvider`, `ManagedIdentityCredentialProvider` (system and user-assigned), `GitHubFederatedCredentialProvider`, `AzureDevOpsFederatedCredentialProvider`, `UsernamePasswordCredentialProvider`.
- **`ICredentialProvider` abstraction** — Custom authentication methods via plug-in implementation.
- **Profile management** — Create, list, select, delete, update, rename, clear profiles. `AuthProfile.Authority` stores full authority URL; `AuthProfile.HomeAccountId` tracks MSAL account identity across sessions ([#59](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/59)).
- **Profile storage v2** — Array-based storage with name-based active profile (migration from v1 auto-deletes on first load) ([#107](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/107)).
- **Secure credential storage** — Platform-native credential storage via `NativeCredentialStore` (Windows Credential Manager, macOS Keychain, Linux Secret Service). `TokenCacheManager.ClearAllCachesAsync()` wipes all caches ([#485](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/485)).
- **Environment-variable authentication** — `EnvironmentVariableAuth` static class for stateless CI/CD via `PPDS_CLIENT_ID`, `PPDS_CLIENT_SECRET`, `PPDS_TENANT_ID`, `PPDS_ENVIRONMENT_URL` (plus optional `PPDS_CLOUD`). All four required variables read together; partial configuration throws. `ConnectionResolver` attempts env-var auth before profile-store lookup ([#706](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/706)).
- **Global Discovery Service integration** — Environment enumeration; resolution by ID, URL, unique name, or partial friendly name. Multi-cloud support: Public, GCC, GCC High, DoD, China, USNat, USSec.
- **`EnvironmentResolutionService`** — Multi-layer environment resolution that tries direct Dataverse connection first (works for service principals) before falling back to Global Discovery. Returns full org metadata ([#88](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/88), [#89](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/89)).
- **`IPowerPlatformTokenProvider` / `PowerPlatformTokenProvider`** — Token acquisition for Power Apps and Power Automate management APIs using interactive browser, device code, or client credentials. Shares MSAL token cache with existing credential providers ([#150](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/150)).
- **`CloudEndpoints.GetPowerAppsApiUrl()` / `GetPowerAutomateApiUrl()`** — Cloud-specific Power Platform API URLs.
- **`EnvironmentConfig` and `EnvironmentConfigStore`** — Per-environment configuration (label, type, color). `EnvironmentType` enum (`Development`, `Test`, `Production`, `Sandbox`, `Default`). `QuerySafetySettings` and `ProtectionLevel` for DML thresholds and production protection, with cross-environment DML policy enforcement.
- **Profile-linked environment tracking** — `EnvironmentConfig.Profiles` list tracks which profile(s) have accessed each environment, enabling per-profile filtering in UI/TUI. `EnvironmentConfigStore.SaveConfigAsync()` accepts optional `profileName` ([#656](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/656)).
- **`TuiStateFile` in `ProfilePaths`** — Enables TUI screen-state and filter persistence across sessions ([#656](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/656)).
- **DI registration** — `AddAuthServices()` extension method registers `ProfileStore`, `EnvironmentConfigStore`, and `NativeCredentialStore`.
- **`CredentialProviderFactory.CreateAsync()`** — Async factory that retrieves secrets from the secure store; supports `PPDS_SPN_SECRET` environment variable; accepts `clientSecretOverride` parameter with precedence over env-var/store lookups ([#107](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/107), [#706](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/706)).
- **`AuthenticationOutput`** — Configurable authentication-message output (consumers can redirect or suppress).
- **`Clone()` methods** — Deep copying on `AuthProfile`, `EnvironmentInfo`, and `ProfileCollection`.
- **`MsalClientBuilder`** — Shared MSAL client setup extracted from credential providers to reduce duplication.
- **Platform-native token caching via MSAL**, JWT claims parsing, and integration tests for service-principal credential providers ([#55](https://github.com/joshsmithxrm/power-platform-developer-suite/issues/55)).
- **`ProfileEncryption` cleartext opt-in for CI/CD** — On non-Windows platforms, `Encrypt()` supports explicit opt-in to base64-encoded cleartext storage via `PPDS_ALLOW_CLEARTEXT=1` environment variable. Without opt-in, throws `AuthenticationException` with error code `Auth.SecureStorageUnavailable` when secure storage is unavailable.
- **Linux MSAL token cache hardening** — Token cache on Linux prefers libsecret (GNOME Keyring / KWallet) and only falls back to unprotected file storage when the keyring is unavailable. Fallback files are pre-created at mode `0600`.
- **Credential store failure error code** — OS-level credential store failures surface as `AuthenticationException` with error code `Auth.CredentialStoreFailure` instead of propagating raw interop exceptions.
- **`AuthenticationOutput` writes to stderr** — Authentication status messages are written to `Console.Error` (stderr) by default, keeping `stdout` clean for data consumers.
- **`ProfileEncryption.Decrypt` error on non-Windows** — On macOS/Linux, attempting to decrypt a legacy `ENCRYPTED:`-prefixed profile value throws `AuthenticationException` with error code `Auth.LegacyEncryptedProfileUnsupported` rather than silently returning empty credentials.

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Auth-v1.2.0...HEAD
[1.2.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Auth-v1.1.2...Auth-v1.2.0
[1.1.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Auth-v1.1.1...Auth-v1.1.2
[1.1.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Auth-v1.1.0...Auth-v1.1.1
[1.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Auth-v1.0.0...Auth-v1.1.0
[1.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Auth-v1.0.0
