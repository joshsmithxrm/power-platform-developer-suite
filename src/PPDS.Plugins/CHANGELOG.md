# Changelog - PPDS.Plugins

All notable changes to PPDS.Plugins will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html), under the rules in [docs/VERSIONING.md](https://github.com/joshsmithxrm/power-platform-developer-suite/blob/main/docs/VERSIONING.md).

## [Unreleased]

## [3.1.3] - Unreleased

### Fixed

- The documentation of `CustomApiParameterAttribute.LogicalEntityName` says that an `Entity` or `EntityCollection` parameter may leave it out (an open type). It said that these types need it. The code has not changed.
- The documentation of `PluginStepAttribute.FilteringAttributes` says that it applies to `Create`, `CreateMultiple`, `Update`, `UpdateMultiple` and `OnExternalUpdated`. It named only `Update`. The code has not changed. (#2687)

## [3.1.2] - 2026-12-24

Only the package's icon and readme changed.

### Fixed

- The package has the PPDS icon on nuget.org, and its page shows the readme of this package. It showed the readme of the whole toolkit, with a missing picture and links that led nowhere. (#2585)

## [3.1.1] - 2026-12-24

The first published 3.1.x version. 3.1.0 was tagged but never published to NuGet, so this release also carries the 3.1.0 changes listed below. Upgrading from 3.0.1 gets both.

### Changed

- The build fails when the public API changes and its list, `PublicAPI.Unshipped.txt`, does not (#1219). The API is the one of 3.1.0.
- `PluginStepAttribute.CanBeBypassed` is false when you leave it out, as Dataverse stores it on a new step (#1666). It was true, and the documentation wrongly called that the Dataverse default. PPDS registers the value only when the attribute sets it, so a step that sets it is registered as before.
- Every build, including one from a clone of the repository, is now fully signed with the strong-name key, which is committed on purpose; `docs/maintainers/RELEASE.md` explains why it is public and why it never changes. Attributes, enums and the net462 target are unchanged. The strong-name identity (`0b0809faff135778`) stays the same and is verified on the package before publication. Plugin deployment, diff and image-update fixes in this release are CLI changes.
- The package is now built from a committed NuGet lock file (`packages.lock.json`), restored in locked mode in CI, so a build tool version cannot change between a reviewed build and the release build (#1669). Consumers see no change: attributes, enums, the net462 target and the package's dependencies are the same.

## [3.1.0] - 2026-11-01 (tagged, not published)

Tagged as `Plugins-v3.1.0` but not published to NuGet. These changes first ship in 3.1.1; the 3.1.0 tag is not reused.

### Changed

- Updated SourceLink build tooling from 10.0.401 to 10.0.403 (#1498). Attribute/enum source and the runtime contract are unchanged; this minor version aligns the coordinated release. Plugin deployment/diff fixes are CLI changes, not new library attribute behavior.

## [3.0.1] - 2026-10-30

### Changed

- Refresh the root README included in the NuGet package and correct the package description's deployment tool name from PPDS.Tools to PPDS CLI.
- Update SourceLink build tooling from 10.0.201 to 10.0.401. Registration attributes, the net462 library target, and the existing strong-name identity (`0b0809faff135778`) are unchanged.

## [3.0.0] - 2026-04-18

Promotes the `2.1.0-beta.1` annotation surface to stable, aligned with the broader PPDS v1.0.0 launch. Source-compatible with 2.x — all attribute additions are additive. No framework target change — still `net462` (Dataverse plugin sandbox requirement).

### Changed

- **BREAKING:** Strong name signing key rotated. The assembly's public key token changed from `87a4b0dac59374c6` to `0b0809faff135778`, which changes the assembly identity. Consumers with strong-name references, binding redirects, or `InternalsVisibleTo` declarations targeting the old token must rebuild against the new identity. No source changes required.

### Added

- **`CustomApiAttribute`** — Code-first registration for Dataverse Custom APIs (name, binding, allowed customization, processing step type, plugin type).
- **`CustomApiParameterAttribute`** — Defines Custom API request/response parameters (multiple may be applied per class).
- **`PluginDeployment` enum** — `ServerOnly`, `Offline`, `Both` for `PluginStepAttribute.Deployment`.
- **`PluginInvocationSource` enum** — `Parent`, `Child` for distinguishing root vs cascaded invocation contexts.
- **`ApiBindingType` enum** — `Global`, `Entity`, `EntityCollection` for Custom API binding scope.
- **`ApiParameterType` enum** — Twelve types (`Boolean`, `DateTime`, `Decimal`, `Entity`, `EntityCollection`, `EntityReference`, `Float`, `Integer`, `Money`, `Picklist`, `String`, `StringArray`, `Guid`).
- **`ParameterDirection` enum** — `Input`, `Output`.
- **`ApiProcessingStepType` enum** — `None`, `AsyncOnly`, `SyncAndAsync`.
- **New `PluginStepAttribute` properties** — `Deployment` (default `ServerOnly`), `RunAsUser` (impersonation user), `CanBeBypassed` (default `true`), `CanUseReadOnlyConnection` (default `false`), `InvocationSource` (default `Parent`).
- **New `PluginImageAttribute` properties** — `Description` for documenting image purpose; `MessagePropertyName` to override the auto-inferred message property.

## [2.0.0] - 2025-12-31

### Added

- `Description` property to `PluginStepAttribute` for documenting step purpose
- `AsyncAutoDelete` property to `PluginStepAttribute` for auto-deleting async job records on success

### Removed

- **BREAKING:** `SecureConfiguration` property removed from `PluginStepAttribute`
  - Secure configuration contains secrets that should never be committed to source control
  - Use environment variables, Azure Key Vault, or Dataverse secure configuration via Plugin Registration Tool instead

## [1.1.1] - 2025-12-29

### Changed

- Added MinVer for automatic version management from git tags
- No functional changes

## [1.1.0] - 2025-12-16

### Added

- Added `SecureConfiguration` property to `PluginStepAttribute` for secure plugin settings

### Changed

- Updated GitHub Actions dependencies (checkout v6, setup-dotnet v5, upload-artifact v6)
- Updated target frameworks: simplified to `net462` only (Dataverse plugin sandbox requirement)
  - Removed net6.0 and net8.0 since plugins must target net462 for Dataverse compatibility

## [1.0.0] - 2025-12-15

### Added

- `PluginStepAttribute` for declarative plugin step registration
  - `Message`, `EntityLogicalName`, `Stage` (required)
  - `Mode`, `FilteringAttributes`, `ExecutionOrder` (optional)
  - `UnsecureConfiguration` for plugin settings
  - `StepId` for multi-step plugins
- `PluginImageAttribute` for defining pre/post images
  - `ImageType`, `Name` (required)
  - `Attributes`, `EntityAlias`, `StepId` (optional)
- `PluginStage` enum (`PreValidation`, `PreOperation`, `PostOperation`)
- `PluginMode` enum (`Synchronous`, `Asynchronous`)
- `PluginImageType` enum (`PreImage`, `PostImage`, `Both`)
- Target framework: `net462` (Dataverse plugin sandbox requirement)
- Strong name signing for Dataverse compatibility
- Full XML documentation
- Comprehensive unit test suite

[Unreleased]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v3.1.2...HEAD
[3.1.2]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v3.1.1...Plugins-v3.1.2
[3.1.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v3.1.0...Plugins-v3.1.1
[3.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v3.0.1...Plugins-v3.1.0
[3.0.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v3.0.0...Plugins-v3.0.1
[3.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v2.0.0...Plugins-v3.0.0
[2.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v1.1.1...Plugins-v2.0.0
[1.1.1]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v1.1.0...Plugins-v1.1.1
[1.1.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/compare/Plugins-v1.0.0...Plugins-v1.1.0
[1.0.0]: https://github.com/joshsmithxrm/power-platform-developer-suite/releases/tag/Plugins-v1.0.0
