# Plugin System

**Status:** Draft
**Last Updated:** 2026-11-12
**Code:** [src/PPDS.Plugins/](../src/PPDS.Plugins/) | [src/PPDS.Cli/Plugins/](../src/PPDS.Cli/Plugins/) | [src/PPDS.Extension/src/panels/](../src/PPDS.Extension/src/panels/)
**Surfaces:** All

---

## Overview

The plugin system enables code-first registration of Dataverse plugins using declarative attributes. Developers annotate plugin classes with `PluginStepAttribute` and `PluginImageAttribute`, then use CLI commands to extract metadata and deploy registrations to Dataverse environments.

### Goals

- **Declarative Registration**: Define plugin steps and images via C# attributes instead of manual registration
- **Code-First Workflow**: Extract registration metadata from compiled assemblies, version-control configuration
- **Idempotent Deployment**: Upsert operations enable safe re-deployment without duplicates

### Non-Goals

- Plugin runtime/execution (that's Dataverse's responsibility)
- Plugin base class implementation (use Microsoft's `IPlugin` interface)
- Secure configuration in annotations (write-only at runtime; can't be read back from Dataverse)
- Service endpoints, webhooks → [service-endpoints.md](./service-endpoints.md)
- Custom APIs → [custom-apis.md](./custom-apis.md)
- Data providers → [data-providers.md](./data-providers.md)
- Plugin profiler (deferred)

---

## Architecture

```
┌─────────────────────┐
│   Plugin Assembly   │  ← Developer annotates classes with attributes
│  (PPDS.Plugins ref) │
└─────────┬───────────┘
          │
          ▼
┌─────────────────────┐
│  AssemblyExtractor  │  ← Reads attributes via MetadataLoadContext
│   / NupkgExtractor  │
└─────────┬───────────┘
          │
          ▼
┌─────────────────────┐
│ registrations.json  │  ← Version-controlled configuration
└─────────┬───────────┘
          │
          ▼
┌─────────────────────┐
│ PluginRegistration  │  ← Upserts to Dataverse
│      Service        │
└─────────┬───────────┘
          │
          ▼
┌─────────────────────┐
│     Dataverse       │  ← PluginAssembly, PluginType,
│  (Live Environment) │     SdkMessageProcessingStep, ...Image
└─────────────────────┘
```

### Components

| Component | Responsibility |
|-----------|----------------|
| `PPDS.Plugins` | Attribute library referenced by plugin assemblies |
| `AssemblyExtractor` | Reads plugin metadata from DLLs without execution |
| `NupkgExtractor` | Extracts plugins from NuGet packages |
| `PluginRegistrationService` | CRUD operations for Dataverse plugin entities |
| `DeployCommand` | Orchestrates configuration-driven deployment |

### Dependencies

- Uses patterns from: [architecture.md](./architecture.md) (Application Services, Connection Pooling)
- Uses: [connection-pooling.md](./connection-pooling.md) for Dataverse access

---

## Specification

### Core Requirements

1. Plugin attributes must be extractable without loading executable code
2. Extraction must support both loose DLLs and NuGet packages
3. Deployment must be idempotent (upsert semantics)
4. Configuration must be serializable to JSON for version control

### Primary Flows

**Extract → Deploy Workflow:**

1. **Annotate**: Developer adds `PluginStepAttribute` and `PluginImageAttribute` to plugin classes
2. **Build**: Compile assembly referencing `PPDS.Plugins`
3. **Extract**: Run `ppds plugins extract <assembly.dll>` to generate `registrations.json`
4. **Deploy**: Run `ppds plugins deploy registrations.json` to upsert to Dataverse
5. **Clean** (optional): Run with `--clean` to remove orphaned registrations

**Imperative Registration:**

1. **Register Assembly**: `ppds plugins register assembly <path.dll>`
2. **Register Type**: `ppds plugins register type <assembly-id> <type-name>`
3. **Register Step**: `ppds plugins register step <type-id> <message> <entity> <stage>`
4. **Register Image**: `ppds plugins register image <step-id> <name> <image-type>`

### Constraints

- Loose plugin assemblies may target a Dataverse-supported .NET Framework version (4.6.2 through 4.8)
- NuGet plugin packages must contain a `lib/net462`, `lib/net471`, or `lib/net48` asset group (preferred in that order when several are present)
- Assemblies must be strong-named for Dataverse registration
- `ExecutionOrder` must be 1-999999
- All service methods for operations >1 second must accept `IProgressReporter` (Constitution A3): deploy, extract, cascade unregister, bulk enable/disable

### Single-file extraction verification

The distributed CLI selects net10.0; the independent cache-location probe stays
net8.0 and plugin fixtures/reference assemblies stay net462. The runtime/source
and no-publish VSIX contracts are specified in [release-cycle.md](./release-cycle.md).

The PR test gate must run the published self-contained, single-file CLI on Windows,
Linux, and macOS against a deterministic local net462 plug-in fixture. Copy only the
executable into an isolated directory and give each scenario fresh temporary/config
storage. On fresh native runners, require the actual protected account cache to be
absent before extraction; run unit tests afterward so they cannot prepopulate it.
Compare every cached file byte-for-byte with the archive embedded by that publish,
so installed frameworks, publish sidecars, or an earlier cache cannot mask missing
embedded references. Local reuse must be explicitly reported as warm-cache-only
verification and must not remove existing caches. Validate registrations, cold/warm cache behavior,
explicit dependency resolution, and structured failure output without Dataverse access.

The metadata resolver is seeded from the target assembly's directory, then `--reference-dir`
directories, then the framework references; the first assembly of each simple name wins.
For a .NET Framework or .NET Standard target the embedded net462 reference assemblies come
before the process runtime directory. For a modern .NET target (no `mscorlib` reference, and
a reference to `System.Private.CoreLib` or to `System.Runtime` 4.2 or later) the runtime
directory comes first, so post-4.6.2 API surface resolves in framework-dependent runs; the
embedded set remains the fallback where the runtime directory has no loose assemblies (#1331).

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-56 | Extraction fixture compilation uses portable restored net462 references, with no Windows framework installation paths | `Extract_WithoutRuntimeDirectory_SucceedsViaEmbeddedReferenceAssemblies` | ✅ |
| AC-57 | The actual single-file executable extracts DLL registrations and images using fresh embedded references and returns identical metadata on cache reuse | `SingleFileExtractionTests.test_dll_extraction_cold_and_warm_cache` | ✅ |
| AC-58 | The single-file executable extracts a local net462 NuGet plug-in package without bundled framework or Dataverse SDK assemblies | `SingleFileExtractionTests.test_package_extraction` | ✅ |
| AC-59 | Missing plug-in dependencies fail with structured errors and resolve via `--reference-dir`; malformed packages fail instead of returning empty success | `SingleFileExtractionTests.test_missing_dependency_and_reference_dir`, `SingleFileExtractionTests.test_invalid_package_reports_error` | ✅ |
| AC-140 | A modern .NET assembly that uses post-4.6.2 API surface extracts in a framework-dependent run because the runtime directory precedes the embedded net462 facades for it, while .NET Framework targets keep the embedded facades first | `Extract_ModernTargetReferencingPostNet462Surface_Succeeds`, `BuildResolverPaths_ModernTarget_PrefersRuntimeDirectoryOverEmbeddedFacades`, `BuildResolverPaths_NetFrameworkTarget_KeepsEmbeddedFacadesAheadOfRuntimeDirectory`, `TargetsModernDotNet_DistinguishesModernFromNetFrameworkTargets` | ✅ |

### NuGet Plugin Package Registration

- The root `.nuspec` `<id>` and `<version>` elements are the authoritative package metadata.
- A `lib/net462`, `lib/net471`, or `lib/net48` asset group is required and selected before extraction or registration; unsupported groups fail locally with retargeting guidance.
- First-time registration creates `pluginpackage` with the verified solution publisher prefix plus the complete nuspec ID as `name` and `uniquename`, the nuspec `version`, base64 `content`, and solution association.
- Re-deployment updates only package content because Dataverse package name and version are immutable after creation.
- Missing or inconsistent `.nuspec` metadata fails with a structured validation error before a Dataverse write is attempted.
- PPDS inspects every supported-framework assembly and requires exactly one unambiguous primary plug-in assembly. A plausible primary contains a concrete runtime `IPlugin` implementation or PPDS registration metadata; ambiguous packages fail locally and list the candidate assembly names.
- A runtime `IPlugin` assembly with no PPDS registration attributes uses its manifest simple name and records its concrete runtime type names in `allTypeNames`; extraction does not invent steps or annotated type registrations. Detection follows resolvable base classes and derived interfaces across assembly boundaries, verifies the complete referenced assembly identity (including `Microsoft.Xrm.Sdk` version 9.0.0.0, neutral culture, and its official public-key token) rather than trusting simple names, and reports unresolved inheritance with `--reference-dir` guidance. A base class from the official `Microsoft.Xrm.Sdk` assembly is known not to be a plug-in and is not resolved, because no class in that assembly implements `IPlugin`; an SDK interface is still resolved. A package with an assembly of early-bound classes therefore needs no `--reference-dir`. All registration metadata (`PluginStep`, `PluginImage`, `CustomApi`, and `CustomApiParameter`) is trusted only from the official strong-named `PPDS.Plugins` assembly. Every runtime or annotated handler must also be a public, concrete, closed class with a public instance constructor having exactly one of the Dataverse-supported signatures: `()`, `(string)`, or `(string, string)`.
- Before authentication, environment resolution, or any Dataverse call, dry-run and real deploy canonicalize and buffer every configured artifact exactly once. Repeated paths, duplicate root package IDs, a stale configured identity (for a package or a single assembly), any missing or no-longer-deployable configured plug-in type, stripped per-type plug-in evidence, unresolved added candidate ancestry, or any additional plausible primary abort the whole configuration. The retained bytes drive inspection and upload, so concurrent path replacement cannot create a validate/upload split or partial application of later assemblies and Custom APIs. Cancellation is checked at each assembly and registration boundary so later assemblies, steps, images, and APIs cannot continue after a cancellation signal.
- Extraction records a package-content SHA-256 and performs metadata, containment, and extraction against one immutable snapshot. Deploy normally proves every configured type and package-wide ambiguity from package-local metadata; the digest may preserve only unresolved external ancestry from an unchanged `--reference-dir` extraction without persisting machine-specific resolver paths. A digest never waives missing/non-deployable types, contradictory or malformed metadata, or invalid official annotations, and any changed package whose external ancestry cannot be reproven fails closed and must be re-extracted.
- If Dataverse unexpectedly does not expose the validated primary assembly after a successful package upload, deployment returns structured read-only inspection and retry guidance. Any later unregister cleanup is explicitly destructive and separately confirmation-gated; PPDS does not automatically roll back or unregister the package.
- Unsupported-framework errors must state that loose plugin assemblies also require a Dataverse-supported .NET Framework target and strong-name signing; changing packaging alone does not make an unsupported target deployable.

### Validation Rules

| Field | Rule | Error |
|-------|------|-------|
| ExecutionOrder | 1 ≤ value ≤ 999999 | "Execution order must be between 1 and 999999" |
| Message | Non-empty SDK message name | "Message is required" |
| Entity | Valid logical name or "none" | "Entity is required" |
| Stage | Valid PluginStage enum | "Invalid stage" |

---

## Core Types

### PluginStepAttribute

Defines plugin step registration configuration. Applied to plugin classes to specify how the plugin registers in Dataverse. Multiple attributes create multiple step registrations.

```csharp
[PluginStep(
    Message = "Update",
    EntityLogicalName = "account",
    Stage = PluginStage.PostOperation,
    Mode = PluginMode.Asynchronous,
    FilteringAttributes = "name,telephone1")]
public class AccountUpdatePlugin : PluginBase { }
```

The implementation ([`PluginStepAttribute.cs:1-122`](../src/PPDS.Plugins/Attributes/PluginStepAttribute.cs#L1-L122)) provides properties for:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Message` | string | Required | SDK message (Create, Update, Delete, etc.) |
| `EntityLogicalName` | string | Required | Entity logical name ("none" for entity-agnostic) |
| `SecondaryEntityLogicalName` | string | null | Secondary entity for relationship-based messages (Associate, Disassociate) |
| `Stage` | PluginStage | Required | Pipeline stage (PreValidation, PreOperation, PostOperation) |
| `Mode` | PluginMode | Synchronous | Execution mode |
| `FilteringAttributes` | string | null | Comma-separated attributes that trigger plugin |
| `ExecutionOrder` | int | 1 | Execution priority (lower = first) |
| `Name` | string | null | Display name for step (auto-generated if not set: "{Type}: {Message} of {Entity}") |
| `UnsecureConfiguration` | string | null | Plain-text configuration string passed to plugin constructor |
| `Description` | string | null | Description of what the step does (stored as Dataverse metadata) |
| `StepId` | string | null | ID for associating images with specific steps |
| `AsyncAutoDelete` | bool | false | Auto-delete async job on success |
| `Deployment` | PluginDeployment | ServerOnly | Deployment target (ServerOnly, Offline, Both) |
| `RunAsUser` | string | null | Impersonation: "CallingUser", GUID, email, or domain name; deployment rejects unsupported "System" shorthand |
| `CanBeBypassed` | bool | true | Whether `BypassBusinessLogicExecution` can skip this step |
| `CanUseReadOnlyConnection` | bool | false | Whether step can use read-only DB connection (perf optimization) |
| `InvocationSource` | PluginInvocationSource | Parent | Pipeline invocation: Parent or Child |

### PluginImageAttribute

Defines pre-image or post-image configuration. Images provide entity snapshots before/after operations.

```csharp
[PluginImage(
    ImageType = PluginImageType.PreImage,
    Name = "PreImage",
    Attributes = "name,telephone1,revenue")]
```

The implementation ([`PluginImageAttribute.cs:1-91`](../src/PPDS.Plugins/Attributes/PluginImageAttribute.cs#L1-L91)) provides properties for:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `ImageType` | PluginImageType | Required | PreImage, PostImage, or Both |
| `Name` | string | Required | Key in PreEntityImages/PostEntityImages |
| `Attributes` | string | null | Comma-separated attributes (null = all) |
| `EntityAlias` | string | null | Entity alias (defaults to Name) |
| `StepId` | string | null | Associates image with specific step |
| `Description` | string | null | Documentation for the image purpose |
| `MessagePropertyName` | string | null | Override auto-inferred message property (e.g., "Target") |

### PluginStage Enum

```csharp
public enum PluginStage
{
    PreValidation = 10,   // Before main validation
    PreOperation = 20,    // Before database write
    PostOperation = 40    // After database commit
}
```

([`PluginStage.cs:1-26`](../src/PPDS.Plugins/Enums/PluginStage.cs#L1-L26))

### PluginMode Enum

```csharp
public enum PluginMode
{
    Synchronous = 0,   // Blocks operation
    Asynchronous = 1   // Background execution
}
```

([`PluginMode.cs:1-20`](../src/PPDS.Plugins/Enums/PluginMode.cs#L1-L20))

### PluginImageType Enum

```csharp
public enum PluginImageType
{
    PreImage = 0,   // Snapshot before operation
    PostImage = 1,  // Snapshot after operation
    Both = 2        // Both snapshots (PostOperation only)
}
```

([`PluginImageType.cs:1-26`](../src/PPDS.Plugins/Enums/PluginImageType.cs#L1-L26))

### PluginDeployment Enum

```csharp
public enum PluginDeployment
{
    ServerOnly = 0, // Execute on server only (default)
    Offline = 1,    // Execute in Outlook offline client only
    Both = 2        // Execute on server and offline client
}
```

### PluginInvocationSource Enum

```csharp
public enum PluginInvocationSource
{
    Parent = 0, // Execute in parent pipeline (default)
    Child = 1   // Execute in child pipeline only
}
```

### IPluginRegistrationService

Service interface for all plugin CRUD operations ([`IPluginRegistrationService.cs`](../src/PPDS.Cli/Plugins/Registration/IPluginRegistrationService.cs)). 42 Task-returning declarations across the service interface:

| Group | Count | Purpose |
|-------|-------|---------|
| Query | 7 | List assemblies, packages, types, steps, images |
| Lookup | 12 | Get by name, ID, or composite key |
| Create/Upsert | 5 | Upsert assembly, package, type, step, image |
| Delete | 3 | Delete image, step, type |
| Unregister | 5 | Cascade unregister with force option |
| Download | 2 | Download assembly/package binary |
| Update | 2 | Update step/image properties |
| Solution | 1 | Add component to solution |

#### Query Operations

```csharp
Task<List<PluginAssemblyInfo>> ListAssembliesAsync(
    string? assemblyNameFilter = null, PluginListOptions? options = null,
    CancellationToken cancellationToken = default);
Task<List<PluginPackageInfo>> ListPackagesAsync(
    string? packageNameFilter = null, PluginListOptions? options = null,
    CancellationToken cancellationToken = default);
Task<List<PluginAssemblyInfo>> ListAssembliesForPackageAsync(
    Guid packageId, CancellationToken cancellationToken = default);
Task<List<PluginTypeInfo>> ListTypesForPackageAsync(
    Guid packageId, CancellationToken cancellationToken = default);
Task<List<PluginTypeInfo>> ListTypesForAssemblyAsync(
    Guid assemblyId, CancellationToken cancellationToken = default);
Task<List<PluginStepInfo>> ListStepsForTypeAsync(
    Guid pluginTypeId, PluginListOptions? options = null,
    CancellationToken cancellationToken = default);
Task<List<PluginImageInfo>> ListImagesForStepAsync(
    Guid stepId, CancellationToken cancellationToken = default);
```

#### Lookup Operations

```csharp
Task<PluginAssemblyInfo?> GetAssemblyByNameAsync(string name, CancellationToken cancellationToken = default);
Task<PluginAssemblyInfo?> GetAssemblyByIdAsync(Guid id, CancellationToken cancellationToken = default);
Task<PluginPackageInfo?> GetPackageByNameAsync(string name, CancellationToken cancellationToken = default);
Task<PluginPackageInfo?> GetPackageByIdAsync(Guid id, CancellationToken cancellationToken = default);
Task<PluginTypeInfo?> GetPluginTypeByNameOrIdAsync(string nameOrId, CancellationToken cancellationToken = default);
Task<PluginStepInfo?> GetStepByNameOrIdAsync(string nameOrId, CancellationToken cancellationToken = default);
Task<PluginImageInfo?> GetImageByNameOrIdAsync(string nameOrId, CancellationToken cancellationToken = default);
Task<Guid?> GetSdkMessageIdAsync(string messageName, CancellationToken cancellationToken = default);
Task<Guid?> GetSdkMessageFilterIdAsync(
    Guid messageId, string primaryEntity, string? secondaryEntity = null,
    CancellationToken cancellationToken = default);
Task<Guid?> GetAssemblyIdForPackageAsync(
    Guid packageId, string assemblyName, CancellationToken cancellationToken = default);
Task<PluginTypeInfo?> GetPluginTypeByNameAsync(string typeName, CancellationToken cancellationToken = default);
Task<PluginStepInfo?> GetStepByNameAsync(string stepName, CancellationToken cancellationToken = default);
```

#### Create/Upsert Operations

```csharp
Task<Guid> UpsertAssemblyAsync(
    string name, byte[] content, string? solutionName = null,
    CancellationToken cancellationToken = default);
Task<Guid> UpsertPackageAsync(
    string packageName, byte[] nupkgContent, string? solutionName = null,
    CancellationToken cancellationToken = default);
Task<Guid> UpsertPluginTypeAsync(
    Guid assemblyId, string typeName, string? solutionName = null,
    CancellationToken cancellationToken = default);
Task<Guid> UpsertStepAsync(
    Guid eventHandlerId, string eventHandlerType, PluginStepConfig stepConfig,
    Guid messageId, Guid? filterId, string? solutionName = null,
    CancellationToken cancellationToken = default);
Task<Guid> UpsertImageAsync(
    Guid stepId, PluginImageConfig imageConfig, string messageName,
    CancellationToken cancellationToken = default);
```

#### Delete Operations

```csharp
Task DeleteImageAsync(Guid imageId, CancellationToken cancellationToken = default);
Task DeleteStepAsync(Guid stepId, CancellationToken cancellationToken = default);
Task DeletePluginTypeAsync(Guid pluginTypeId, CancellationToken cancellationToken = default);
```

#### Unregister Operations

Cascade unregister with optional `force` for child deletion. Returns `UnregisterResult` with counts.

Assemblies materialized from a NuGet plugin package are owned by the
`pluginpackage` record and cannot be deleted directly. Forced package
unregistration deletes manually registered descendants first, then deletes the
package and lets Dataverse cascade its owned assembly records. PPDS must never
send a direct `pluginassembly` delete for a package-owned assembly. The
Dataverse `pluginpackage_pluginassembly` relationship defines this behavior as
[`Delete: Cascade`](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/reference/entities/pluginassembly#pluginpackage_pluginassembly).
Direct assembly unregistration detects this ownership before deleting any
descendants and directs the user to unregister the owning package instead.

```csharp
Task<UnregisterResult> UnregisterImageAsync(Guid imageId, CancellationToken cancellationToken = default);
Task<UnregisterResult> UnregisterStepAsync(
    Guid stepId, bool force = false, CancellationToken cancellationToken = default);
Task<UnregisterResult> UnregisterPluginTypeAsync(
    Guid pluginTypeId, bool force = false, CancellationToken cancellationToken = default);
Task<UnregisterResult> UnregisterAssemblyAsync(
    Guid assemblyId, bool force = false, CancellationToken cancellationToken = default);
Task<UnregisterResult> UnregisterPackageAsync(
    Guid packageId, bool force = false, CancellationToken cancellationToken = default);
```

#### Package Unregistration Acceptance Criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-33 | `plugins unregister package --force` deletes descendant registrations and the package without directly deleting package-owned assemblies; Dataverse cascades those assemblies with the package | `UnregisterPackageAsync_Force_DeletesPackageWithoutDirectlyDeletingOwnedAssembly` | ✅ |
| AC-34 | Direct assembly unregistration rejects a package-owned assembly before deleting descendants and identifies the owning package command | `UnregisterAssemblyAsync_ThrowsBeforeDeletingChildren_WhenAssemblyBelongsToPackage` | ✅ |

#### Download Operations

```csharp
Task<(byte[] Content, string FileName)> DownloadAssemblyAsync(
    Guid assemblyId, CancellationToken cancellationToken = default);
Task<(byte[] Content, string FileName)> DownloadPackageAsync(
    Guid packageId, CancellationToken cancellationToken = default);
```

Package downloads preserve the legacy base64 `content` path and synthesized NuGet
filename. If content is empty, the service reads the exact package's `package` and
`fileid` file-column identifiers and downloads the sole populated column using
`InitializeFileBlocksDownload` and `DownloadBlock`. It never chooses between two
populated columns or mutates the package. Download responses must declare a valid
size and chunking capability; each block must match the requested length. Errors
return no partial file and do not expose the continuation token or SDK diagnostics.
The initialization and all blocks share one pool lease to preserve the caller
identity: token portability across different application users is undocumented.
This coupled transfer is a D2 exception; the lease is disposed on every exit.

A three-argument overload accepts `IProgressReporter` for byte progress. The existing
two-argument method and filename remain unchanged; the interface overload has a
default implementation so existing service implementors remain compatible.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-109 | Nonempty legacy content downloads without file-column queries and retains the existing filename; empty content uses only the exact requested package and sole populated file column, without writes. | `PackageDownloadTests.LegacyContent_PreservesFilenameWithoutFileRequests`, `FileColumn_UsesExactPackageAndObservedColumn` | Passed (net10.0) |
| AC-110 | Missing file columns retain NoContent; ambiguous or invalid identifiers fail before initializing a download. | `PackageDownloadTests.MissingFileColumns_PreservesNoContent`, `AmbiguousOrInvalidFileColumns_StopBeforeDownload` | Passed (net10.0) |
| AC-111 | Download honors IsChunkingSupported, validates declared size/token and exact block lengths, and never returns truncated or oversized data. | `PackageDownloadTests.ChunkedDownload_UsesRemainingLengthsAndOffsets`, `UnchunkedDownload_RequestsEntireFile`, `InvalidInitialization_StopsBeforeBlocks`, `InvalidBlock_StopsWithoutReturningPartialFile` | Passed (net10.0) |
| AC-112 | Cancellation stops subsequent requests; SDK/format failures are coded with private inner diagnostics while auth/connection failures preserve recovery classification. One lease pins the transfer principal and all leases are disposed. | `PackageDownloadTests.CancellationAfterBlock_StopsNextRequest`, `SdkFailure_IsCodedWithoutTokenLeak`, `InvalidLegacyBase64_IsCoded`, `ConnectionFailure_PreservesRecoveryClassification` | Passed (net10.0) |
| AC-113 | Optional byte progress is available without changing the established two-argument download contract or adding an abstract interface obligation. | `PackageDownloadTests.ProgressOverload_ReportsVerifiedByteCountsAndIsCompatible` | Passed (net10.0) |

#### Update Operations

Package registration distinguishes the literal nuspec artifact ID from Dataverse's
registered name and unique name. A new package uses the selected solution's verified
publisher prefix followed by `_` and the complete nuspec ID. The artifact ID is
never stripped or normalized: for prefix `ppds` and artifact `ppds_Widget`, a new
registration is `ppds_ppds_Widget`. Existing verified legacy registrations retain
their identities and receive content-only updates.

Package resolution is read-only and shared by deployment, capability preflight,
preview and cleanup. It binds the artifact ID and bytes to either an existing GUID
and observed registered identity or an explicit planned creation. Automatic lookup
uses only exact canonical and legacy identities. Exact unique-name matches take
precedence over display-name fallback; competing GUIDs within the chosen tier are
an error. Every selected existing package's stored nuspec ID must match the incoming
artifact ID. Explicit update selectors bind one target and never fall through to
creation. Without a solution, PPDS can update a verified exact existing target but
does not guess a publisher, search arbitrary suffixes or create a new package.

All package resolution and configured-step capability checks complete before the
first planned package or assembly mutation. Batch preflight also refuses a planned
creation whose unique name intersects another automatic plan's exact canonical or
legacy lookup candidates, regardless of configuration order or whether that other
plan selects an existing package. This prevents an earlier creation from invalidating
a later plan. Existing unique-name precedence and explicit target selection remain
unchanged. Upload rechecks the resolved identity
and artifact, and cleanup retains its exact GUID, ownership, protection and complete
inventory checks. A disappeared or changed target fails rather than being silently
reselected. These observations reduce partial work but do not provide a transaction
against concurrent Dataverse changes.

Standalone cleanup uses a lookup-only package observation. An absent exact target
is reported as `no-existing-package-observed` for version 2 and remains a no-op for
legacy cleanup; it does not require a publisher for a creation that cleanup will
never perform. Supplied solution information and existing targets retain their
identity and protection checks. Revalidation preserves lookup-only intent and
refuses a newly appeared or changed target. Cleanup observations cannot authorize
an upload, and absent cleanup candidates do not participate in creation-alias
checks. A lookup without a solution covers the exact literal artifact identity;
it does not infer a publisher or establish absence across the whole environment.

An upload acknowledgement alone does not advance the expected package content.
Before subsequent step writes or cleanup, an exact-ID readback verifies the registered
identity and downloaded bytes against the planned artifact, producing a new immutable
resolution. The original observation remains unchanged. Post-deployment Diff uses
the acknowledged assembly and package IDs, and does not substitute a same-named
assembly from another package. A step selected for update that disappears is an error,
not permission to create a replacement.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-115 | Canonical creation uses the verified publisher plus literal artifact ID; existing verified identities remain unchanged, and no solution or unknown publisher prevents new creation. | `PluginPackageIdentityTests.CanonicalCreate_BindsVerifiedPublisherAndLiteralArtifactId`, `ExistingPackage_VerifiesStoredArtifactAndPreservesNames`, `NoSolution_UpdatesExactLegacyButRefusesCreate`, `UnknownSolutionOrPublisher_RefusesBeforeWrites` | Passed offline (net10.0) |
| AC-116 | Resolution rejects competing exact identities within the selected tier, verifies stored artifact identity, and requires selected-solution membership for display-name fallback. | `PluginPackageIdentityTests.CanonicalAndLegacyMatches_RefuseCompetingIdsBeforeDownload`, `UniqueName_OutranksDisplayNameCollision`, `DisplayFallback_RequiresSelectedSolutionMembership` | Passed offline (net10.0) |
| AC-117 | Explicit updates remain bound to their GUID; changed artifact bytes or stale resolutions fail before mutation, and assembly-name ambiguity never chooses an arbitrary row. | `PluginPackageIdentityTests.ExplicitUpdate_PinsIdAndNeverCreates`, `StaleResolution_RefusesBeforeWrites`, `ChangedArtifactBytes_RefusesBeforeRequests`, `DuplicateAssemblyName_RefusesAmbiguousBinding` | Passed offline (net10.0) |
| AC-118 | Whole-config preflight uses resolved package identities, so a later prefixed package's unsupported reset prevents earlier package/assembly writes; equal and genuinely new steps use their correct update/create capability. | `ResolvedPackageOrchestrationTests.Execute_PrefixedExistingPackageResetRefusesBeforeAnyAssemblyWrites`, `Preflight_EqualOrNewStepUsesTheResolvedPackageTarget` | Passed offline (net10.0) |
| AC-119 | Cleanup consumes verified post-upload identity without rewriting the original ownership observation, and final Diff never falls back to a same-named sibling assembly. | `ResolvedPackageOrchestrationTests.Cleanup_UsesVerifiedSuccessorWithoutChangingOriginalOwnership`, `Verification_BoundAssemblyNeverFallsBackToSameNamedSibling` | Passed offline (net10.0) |
| AC-120 | Incoming and stored packages require exactly one root nuspec; invalid canonical lengths and acknowledged-but-unchanged uploads fail before dependent writes. Verified successors preserve collision and selected-solution checks. | `PluginPackageIdentityTests.MultipleRootNuspecs_RejectIncomingAndStoredAmbiguity`, `CanonicalLength_IsCheckedBeforeAnyWrite`, `AcknowledgedButUnchangedUpload_DoesNotAdvanceObservation`, `VerifiedAutomaticSuccessor_StillRejectsNewIdentityCollision`, `ExplicitDisplaySelector_RetainsMembershipRequirementAfterUpload` | Passed offline (net10.0) |
| AC-121 | Added interface operations remain non-abstract and fail closed for unsupported implementors; an ambiguous or missing planned step cannot become a creation. | `PluginPackageIdentityTests.InterfaceDefaults_PreserveImplementorCompatibilityAndFailClosed`, `PluginStepFieldCapabilityTests.PlannedExistingStep_AmbiguousRead_RefusesBeforeAnyMutation` | Passed offline (net10.0) |
| AC-122 | Whole-config preflight rejects planned creations that alter another automatic plan's exact lookup candidates in either order, including an existing target; distinct packages, existing unique-name precedence and explicit targets remain valid. | `ResolvedPackageOrchestrationTests.Execute_PackageCreateAliasConflictRefusesBeforeAnyWrites`, `PackageIdentityBatch_RefusesCreateAliasesForNewOrExistingPlans`, `PackageIdentityBatch_DistinctNewPackageCandidatesAreAllowed`, `PackageIdentityBatch_ExistingUniqueNamesKeepPrecedenceOverDisplayNames`, `PackageIdentityBatch_ExplicitExistingSelectorDoesNotGainAutomaticCandidates`; `PluginPackageIdentityTests.SequentialAliasCreation_InvalidatesOtherAutomaticResolution` reproduces the underlying SDK sequence | Passed offline (net10.0) |
| AC-123 | Standalone v1/v2 cleanup preserves no-op behavior for absent packages without a solution, permits other valid scopes to continue, and never treats lookup-only absence as creation authority; identity rechecks and deployment creation requirements remain intact. | `ImagePruningSafetyTests.ActualCleanCommand_AbsentPackageWithoutSolutionDoesNotBlockExistingScope`, `ActualCleanCommand_AbsentAliasPackagesDoNotInvokeDeploymentCreateGuard`, `PluginPackageIdentityTests.CleanupLookup_AbsenceIsNotCreationAndRevalidatesWithoutPublisherInference`, `CleanupLookup_PresenceChangesInvalidateTheOriginalObservation`, `CleanupLookup_CannotAuthorizeUploadOrAcknowledgeUpload`, `CleanupLookup_PreservesTargetAndSolutionErrors` | Passed offline (net10.0) |

```csharp
Task UpdateStepAsync(Guid stepId, StepUpdateRequest request, CancellationToken cancellationToken = default);
Task UpdateImageAsync(Guid imageId, ImageUpdateRequest request, CancellationToken cancellationToken = default);
```

#### Solution Operations

```csharp
Task AddToSolutionAsync(
    Guid componentId, int componentType, string solutionName,
    CancellationToken cancellationToken = default);
```

### PluginListOptions

Filtering options for list operations ([`IPluginRegistrationService.cs:11-14`](../src/PPDS.Cli/Plugins/Registration/IPluginRegistrationService.cs#L11-L14)).

```csharp
public record PluginListOptions(
    bool IncludeHidden = false,
    bool IncludeMicrosoft = false
);
```

### Info Types

Return types used by query and lookup operations ([`PluginRegistrationService.cs:2271-2360`](../src/PPDS.Cli/Plugins/Registration/PluginRegistrationService.cs#L2271-L2360)).

**PluginAssemblyInfo** (10 properties):

| Property | Type | Description |
|----------|------|-------------|
| `Id` | Guid | Assembly ID |
| `Name` | string | Assembly name |
| `Version` | string? | Assembly version |
| `PublicKeyToken` | string? | Strong name token |
| `IsolationMode` | int | Sandbox (2) or None (1) |
| `SourceType` | int | Database (0), Disk (1), GAC (2) |
| `IsManaged` | bool | Managed solution component |
| `PackageId` | Guid? | Parent package ID (if package-deployed) |
| `CreatedOn` | DateTime? | Creation timestamp |
| `ModifiedOn` | DateTime? | Last modified timestamp |

**PluginPackageInfo** (7 properties):

| Property | Type | Description |
|----------|------|-------------|
| `Id` | Guid | Package ID |
| `Name` | string | Package name |
| `UniqueName` | string? | Package unique name |
| `Version` | string? | Package version |
| `IsManaged` | bool | Managed solution component |
| `CreatedOn` | DateTime? | Creation timestamp |
| `ModifiedOn` | DateTime? | Last modified timestamp |

**PluginTypeInfo** (8 properties):

| Property | Type | Description |
|----------|------|-------------|
| `Id` | Guid | Plugin type ID |
| `TypeName` | string | Fully qualified type name |
| `FriendlyName` | string? | Display name |
| `AssemblyId` | Guid? | Parent assembly ID |
| `AssemblyName` | string? | Parent assembly name |
| `IsManaged` | bool | Managed solution component |
| `CreatedOn` | DateTime? | Creation timestamp |
| `ModifiedOn` | DateTime? | Last modified timestamp |

**PluginStepInfo** (22 properties):

| Property | Type | Description |
|----------|------|-------------|
| `Id` | Guid | Step ID |
| `Name` | string | Step display name |
| `Message` | string | SDK message name |
| `PrimaryEntity` | string | Primary entity logical name |
| `SecondaryEntity` | string? | Secondary entity |
| `Stage` | string | Pipeline stage |
| `Mode` | string | Execution mode |
| `ExecutionOrder` | int | Execution priority |
| `FilteringAttributes` | string? | Triggering attributes |
| `Configuration` | string? | Unsecured configuration |
| `IsEnabled` | bool | Whether step is active |
| `Description` | string? | Step description |
| `Deployment` | string | ServerOnly, Offline, or Both |
| `ImpersonatingUserId` | Guid? | Run-as user ID |
| `ImpersonatingUserName` | string? | Run-as user name |
| `AsyncAutoDelete` | bool | Auto-delete async jobs |
| `PluginTypeId` | Guid? | Parent plugin type ID |
| `PluginTypeName` | string? | Parent plugin type name |
| `IsManaged` | bool | Managed solution component |
| `IsCustomizable` | bool | Whether customizable |
| `CreatedOn` | DateTime? | Creation timestamp |
| `ModifiedOn` | DateTime? | Last modified timestamp |

**PluginImageInfo** (12 properties):

| Property | Type | Description |
|----------|------|-------------|
| `Id` | Guid | Image ID |
| `Name` | string | Image name |
| `EntityAlias` | string? | Entity alias |
| `ImageType` | string | PreImage, PostImage, or Both |
| `Attributes` | string? | Comma-separated attributes |
| `MessagePropertyName` | string? | Message property name |
| `StepId` | Guid? | Parent step ID |
| `StepName` | string? | Parent step name |
| `IsManaged` | bool | Managed solution component |
| `IsCustomizable` | bool | Whether customizable |
| `CreatedOn` | DateTime? | Creation timestamp |
| `ModifiedOn` | DateTime? | Last modified timestamp |

### UnregisterResult

Result of cascade unregister operations ([`PluginRegistrationService.cs:2365-2423`](../src/PPDS.Cli/Plugins/Registration/PluginRegistrationService.cs#L2365-L2423)).

```csharp
public sealed class UnregisterResult
{
    public string EntityName { get; set; }
    public string EntityType { get; set; }     // Package, Assembly, Type, Step, Image
    public int PackagesDeleted { get; set; }
    public int AssembliesDeleted { get; set; }
    public int TypesDeleted { get; set; }
    public int StepsDeleted { get; set; }
    public int ImagesDeleted { get; set; }
    public int TotalDeleted => PackagesDeleted + AssembliesDeleted + TypesDeleted + StepsDeleted + ImagesDeleted;
    public static UnregisterResult operator +(UnregisterResult a, UnregisterResult b); // Combine results
}
```

### StepUpdateRequest and ImageUpdateRequest

Request types for update operations ([`IPluginRegistrationService.cs:447-463`](../src/PPDS.Cli/Plugins/Registration/IPluginRegistrationService.cs#L447-L463)).

```csharp
public record StepUpdateRequest(
    string? Mode = null,
    string? Stage = null,
    int? Rank = null,
    string? FilteringAttributes = null,
    string? Description = null
);

public record ImageUpdateRequest(
    string? Attributes = null,
    string? Name = null
);
```

---

## Versioned registration reconciliation

Registration file version is enforced before connection or artifact writes. Missing
version and "1.0" keep legacy deployment optional omission/null/empty preservation.
Only "2.0" selects full supported nonsecret desired-field reconciliation. Unknown
versions fail validation. `extract --registration-version 2.0` explicitly opts in;
ordinary extraction keeps the legacy/new-file default or an existing merged version.
Generic model JSON does not select deployment intent or discard secure input.
Explicit extraction/output serialization redacts secure values and reports exclusions.

| Field | Legacy v1 deployment | Version 2 desired state |
| --- | --- | --- |
| runAsUser | Omission/null/empty preserves; explicit CallingUser clears | Omission/null/empty defaults CallingUser; explicit GUID/domain/email resolves uniquely |
| filteringAttributes | Omission/null/empty preserves on deploy; diff still compares it against none (1.4.2 parity) | Omission/null/empty clears; applicable Update/UpdateMultiple attribute sets are canonical |
| unsecureConfiguration, step/image description | Omission/null/empty preserves | Omission/null/empty clears; supplied nonempty text remains exact |
| asyncAutoDelete | Omission/null preserves; supplied false/true writes where applicable | Omission/null defaults false for async; true on synchronous is invalid |
| canBeBypassed | Omission/null preserves; supplied booleans write | Omission/null uses the explicit PPDS true default |
| canUseReadOnlyConnection | Omission/null preserves; supplied booleans require target Create/Update capability | Omission/null uses the explicit PPDS false desired default; target Create/Update capability governs writes |
| image attributes | Omission/null/empty preserves on deploy; diff still compares it against none (1.4.2 parity) | Omission/null/empty means all attributes; preview must make this broadening visible |
| deployment, enabled, executionOrder | Existing defaults ServerOnly, true, 1 | Same explicit defaults |
| invocationSource | Omission/null leaves the value Dataverse stored and is not compared; supplied values write | Same: Dataverse stores Child on a new step whatever is sent, so a default would always be drift (#1519) |
| image alias/message property | Existing image-name/message-specific defaults | Same explicit defaults |
| secureConfiguration | Omitted/null preserves; non-null including empty is write-only input | Same write request; a supplied value is listed as excluded (write-only, never read back), is never compared and never makes the comparison incomplete |

Operation-specific capability checks govern the writes supported by the target.
For `canUseReadOnlyConnection`, Create requires explicit target create capability;
Update requires explicit update capability, except that a non-updatable field is
omitted from the SDK payload when its readable, explicitly returned Boolean already
equals the desired value. For a non-updatable field, a differing value, including an
implicit or explicit reset, fails before affected writes. Unknown capability or current value cannot establish
an unchanged value. Desired defaults and Diff remain unchanged; no silent reset,
step deletion/recreation, or persisted acceptance is inferred. Deploy preflights all
configured steps before package/assembly writes and rechecks at the service write
boundary; those observations are not an atomic reservation.

Partial Update text empty strings retain their established exact SDK clear writes;
null/absence preserves. Register/upsert empty placeholders are separate. Explicit
`resetFields` is additive nonsecret intent and cannot conflict with a supplied value.
Original public update-record constructors/Deconstruct and RPC target/profile slots
remain usable. Register mode/rank defaults and non-null result fields stay compatible.

Functional identity includes type/message/primary+secondary entity/stage/mode.
Version 2 extraction treats fresh source/default intent as authoritative rather than
inheriting legacy optional overrides/reset lists; v1 retains its deployment overlay.
Extra steps/images remain drift during ordinary deployment. Version 2 `--clean`
requires an explicit complete image list on every configured step; `images: []`
authorizes clearing that step's owned images under the image-only cleanup contract
below. Omission is rejected before connection. Version 1 keeps its existing cleanup
scope; version 2 retains all parent registrations. No rollback guarantee is made.
Assembly/package content, solutions and Custom APIs are outside nonsecret equality.

Diff reads all pages and reports checked/unmanaged/unsupported/excluded coverage.
Hidden records are counted and default to incomplete until `--include-hidden`, which
adds no mutation permission. Missing capabilities cannot become clean equality. A
supplied secure value is listed per step as excluded (write-only, never read back);
it is neither compared nor counted as incomplete, so it never changes status,
success or the exit code. Secure values/hashes and ordinary configuration contents are
not emitted. Version-1 envelope data[] remains; additive metadata and per-assembly
coverage distinguish match/drift/incomplete. Incomplete comparison has success=false;
completed drift has success=true as a completed comparison, but exit 1. Exit 0 means
complete match, 1 complete drift, 12 incomplete (the comparison could not be completed, so
the result is unknown) even with known drift; 2 is reserved for general failures and specific
coded errors retain precedence. `ExitCodes.Incomplete` (12) is distinct from `Failure` (2), so a
script can tell "could not compare" from "crashed" by exit code alone; `metadata.status`
remains available (an error result has an `error` object and no comparison metadata).
A version 2.0 `plugins deploy` that wrote successfully but whose post-deploy verification is
incomplete also exits 12 (drift exits 1; a failed deploy keeps its own failure code, 2 for a generic failure); an unverifiable result is
never reported as success. Pre-release builds exited 2 for incomplete.

Configured images pair with stored images on the same step by one rule, shared by deploy
(update versus create, including dry-run counts), diff, 2.0 deploy verification, the 1.0
preserved-value advisory, 2.0 image cleanup and extraction merge: names are equal ignoring
case (ordinal). Deploy's write path finds the row with a Dataverse name condition, and
Dataverse string conditions are case-insensitive by default, so the write already treats a
case-only difference as the same row; it then writes the configured name. A case-only
difference is therefore the same image: diff reports a modified-image `name` change
(exit 1), deploy updates that row in place (counted as an update), a following diff matches,
and cleanup never selects it for deletion. Only case is covered; names are not trimmed, so
names differing only by trailing whitespace are also distinct to this rule. If the
environment's collation also equates other differences (for example accents or trailing
spaces), the write can update a row this rule does not pair: diff shows a missing plus an
orphaned image and the cleanup plan can list that row for deletion. In `deploy --clean` the
write then renames the planned row, the pre-delete name recheck fails and cleanup stops
without deleting it; standalone `plugins clean` would delete it, and the next deploy would
recreate it. Whether Dataverse equates such names is not established here.

Configured image names on one step that collide ignoring case are a file error
(`Validation.InvalidValue`, exit 3): deploy (both versions, real and dry-run, before
connecting or writing anything, including the assembly upload), diff (before connecting),
2.0 cleanup (`deploy --clean` and `plugins clean`) and extraction (every path: a first
extract, `--force`, JSON output and a merge, before the file is written or the configuration
printed) reject them with a
message naming the step and the names; for extraction the message says the collision is in
the plugin's `[PluginImage]` attributes. When the colliding entries differ in image type (a
pre-image and a post-image with one name), the message suggests a single entry with
`imageType: "Both"`. Version 1.0 `plugins clean` deletes only orphaned steps and types and
never pairs images, so it does not apply this rule. This rejects a 1.0 file that a previous
CLI deployed with the later same-named entry silently overwriting the earlier one.

Stored images whose names collide ignoring case with a configured name are never paired:
diff lists neither as missing or orphaned and reports the step incomplete (exit 12) with
"duplicate image names prevent unambiguous comparison", naming the stored names and image
IDs, saying the collision is in the environment and pointing to
`ppds plugins unregister image <image-id>`. Stored names that collide only with each other
are ordinary orphaned images in diff (drift, exit 1). Cleanup is stricter: it refuses its
whole plan before any mutation (exit 3) whenever a configured step's stored names collide,
naming the stored names and IDs and saying whether a configured image has that name (remove
the extra stored image) or not (remove one or both). When 2.0 deploy verification is not a
match, text-mode deploy prints, on stderr, each assembly's missing, orphaned and modified
entries (property names only, never expected or stored values) and every
unsupported/unverifiable item, then points to `ppds plugins diff`; JSON is unchanged.

When several stored rows match the write's name condition, deploy's image upsert updates the exact-case row, otherwise the
earliest created (then lowest ID), and writes the configured name to it. Extraction merge
keeps inherited image settings across a case-only rename; an exact-case earlier entry wins
over a differently cased sibling, and several case variants in the existing file without an
exact match refuse the merge, naming the step and the existing names.

For missing/1.0 files, diff always compares step `filteringAttributes` and image
`attributes`, as CLI 1.4.2 did. When the file omits one of them (or supplies null/empty)
and it is not listed in `resetFields`, the stored value is compared against none using
the same attribute-set normalisation as a supplied value (trimmed, case-insensitive,
de-duplicated, order-insensitive; empty means none). A non-empty stored value is drift:
a modified-step or modified-image change with expected `(none)` and the normalised stored
value as actual, so `hasDrift` is true and the exit code is 1 (12 when the comparison is
also incomplete). Deploy under 1.0 still preserves the value and runs no verification, so
diff adds guidance: once per text run on stderr, and in JSON as an entry in that
assembly's `data[].warnings`. It says the stored value is not in the file and is preserved
by 1.0 deploy, and offers only the options that apply to the drift found: setting the
property to match (for `filteringAttributes` only on Update/UpdateMultiple steps, since
another message rejects a non-empty value); removing the property from the step or image,
including an explicit null or empty value (`resetFields` is rejected while the property is
present), and listing it in that object's `resetFields` (`"resetFields": ["filteringAttributes"]`
on the step, `"resetFields": ["attributes"]` on the image; a 1.0 deploy then clears it, and a
cleared image list selects all attributes); or adopting version 2.0 (the shared adoption text).
A field already listed in `resetFields` is managed, so it is compared once as an ordinary
reset and gets no compared-omission guidance. Non-Update steps are compared too (1.4.2 parity).

Every other omitted optional property under missing/1.0 is not compared. Diff and deploy
report those that are preserved but differ from what 2.0 would write: diff prints a
labelled stderr notice and adds `data[].preservedLegacyValues`; deploy (real and dry-run)
prints one stderr notice and adds `data[].preservedLegacyValues` from the rows it already
read. Diff does not repeat `filteringAttributes` or image `attributes` there, because it
reports them as drift; deploy's notice still lists them, under a separate heading stating
they are preserved by deploy but reported as drift by `plugins diff` (deploy's exit code is
unaffected; the JSON items are unchanged). Items carry path, property,
stored and version2Value; unsecure configuration is redacted and secure configuration is
never listed. This notice is advisory only: 1.0 writes, status and exit codes are unchanged.

Real v2 deployment performs read-only verification after acknowledged writes; drift
or incomplete coverage yields overall non-success and retained mutation outcomes.
Dry-run is explicitly preview-only. No server persistence or cleanup is inferred
from a local plan, SDK acknowledgement, upsert ID or offline test. Error/cancellation
retains acknowledged/unknown effects without rollback or automatic retry.

Direct step Update with an explicitly supplied `invocationSource` performs one
fresh read of that exact step after the update is acknowledged. Only a matching,
typed stored value verifies that requested field. A mismatch returns
`Plugin.UpdateNotPersisted`; a missing/wrong row, absent/malformed value or failed
read returns `Plugin.VerificationFailed`. Cancellation preserves its token and
acknowledgement journal on the service exception, and CLI output reports
persistence as unverified. The RPC handler preserves that exception in process;
the JSON-RPC wire response remains standard cancellation (`-32800`) without a
mutation receipt. Remote callers must not infer that cancellation prevented the
write. Coded RPC errors preserve the safe step/value message and the in-process
typed journal, without copying arbitrary diagnostic data. No failure retries,
rolls back or recreates the step. Other fields in the same update
are acknowledged but are not thereby verified. Omitted invocation source, Upsert
and v1 Deploy retain their existing behavior. This does not classify the field as
globally non-updatable or change its default or Diff semantics.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-124 | Explicit direct invocation-source Update reports success only after a fresh exact-row typed match; a retained different value fails without retry, and CLI/RPC propagate the coded failure. | `ExplicitInvocationSource_PersistedValueSucceedsAfterFreshRead`, `ExplicitInvocationSource_RetainedValueFailsWithAcknowledgement`, `CliUpdateStep_VerificationFailureIsNonSuccess`, `RpcUpdateStep_VerificationFailureIsNonSuccess` | Passed offline (net10.0) |
| AC-125 | Missing/malformed stored evidence, read failure and cancellation preserve acknowledged service effects and safe diagnostics; CLI shows the cancellation warning while RPC wire cancellation retains its standard response without a mutation receipt. Omission preserves established single-write behavior. | `ExplicitInvocationSource_InvalidReadbackIsUnverified`, `ExplicitInvocationSource_ReadFailureIsSafeAndRetainsAcknowledgement`, `ExplicitInvocationSource_CancellationRetainsTokenAndAcknowledgement`, `OmittedInvocationSource_DoesNotAddVerification`, `CliUpdateStep_CancelledVerificationReportsAcknowledgedUnverifiedFailure`, `RpcUpdateStep_CancelledVerificationPreservesExceptionTokenAndAcknowledgement`, `RpcUpdateStep_CancelledWireResponseDoesNotExposeMutationReceipt` | Passed offline (net10.0) |
| AC-126 | Real v2 command orchestration treats acknowledged Parent write, supplied in the file, followed by stored Child as drift/non-success with its acknowledgement retained and no retry or deletion; a file that omits it matches. The hidden main-operation step Dataverse adds for a Custom API is excluded: it is not orphaned and does not make a comparison incomplete. | `Version2_AcknowledgedParentWriteRetainingChildIsDriftWithoutRetry`, `Version2_OmittedInvocationSource_IsNotDriftWhenDataverseStoresChild`, `Version2_OnlyAStepDataverseAddedIsNotOrphaned`, `StepDataverseAddsForACustomApi_IsExcludedAndTheComparisonStaysComplete` | Passed offline (net10.0) |
| AC-133 | For each #1519 step/image property, a 2.0 deploy with a value followed by a 2.0 deploy without it leaves the stored row at the PPDS default, deploy self-verification matches and diff exits 0; the same sequence under 1.0 preserves the value and, for every property except `filteringAttributes` and image `attributes` (AC-138), diff exits 0 and the preserved-value notice lists it. Runs the actual command pipelines and step/image service code against a stateful in-memory row store that honours each query's ColumnSet and link entities, not Dataverse. | `PluginRoundTripConvergenceTests.Version2_ValueThenOmission_ConvergesStoredRowToDefaultAndDiffMatches`, `PluginRoundTripConvergenceTests.Version1_ValueThenOmission_PreservesStoredValueDiffMatchesAndNoticeListsIt` | Passed offline; live convergence unobserved |
| AC-134 | Supplied secure configuration is written, preserved when later omitted, never printed, and does not make a 2.0 deploy or diff non-success. | `SecureConfiguration_SuppliedThenOmitted_IsPreservedAndNeverMakesVerificationFail`, `Version2_SuppliedSecureConfiguration_DeploySucceedsAndVerificationIsComplete`, `RealCommand_SuppliedSecureConfiguration_DoesNotChangeStatusOrExit` | Passed offline |
| AC-135 | Missing/1.0 diff and deploy report preserved values that differ from 2.0 defaults (text notice and additive `preservedLegacyValues`) without changing status or exit code, redacting unsecure configuration; deploy uses no additional reads, and the advisory is computed outside the write path so a failure in it only omits the notice. | `LegacyOmittedValues_AreReportedAsPreservedNoticeWithoutChangingExit`, `LegacyNotice_IsAbsentWhenStoredValuesEqualVersion2DefaultsAndForVersion2Files`, `Version1_TextAndJson_ReportPreservedValuesThatVersion2WouldChange`, `Version1_AdvisoryFailure_NeverChangesWritesSuccessOrExit`, `EveryVersion2ResettableField_HasASharedStoredValueMappingAndIsReported`, `TryCollect_FailureOmitsTheAdvisoryInsteadOfThrowing`, `StepPaths_IncludeTheAssemblySoSameNamedStepsStayDistinct` | Passed offline |
| AC-138 | Missing/1.0 diff compares an unset (absent, null or empty) step `filteringAttributes` and image `attributes` against none as CLI 1.4.2 did, for every message: a non-empty stored value (after attribute-set normalisation) is a modified entry with expected `(none)`, exit 1 and `success=true`/`status=drift`, and is not repeated in diff's `preservedLegacyValues`. Resolution guidance is printed once per text run on stderr (nothing on the real stdout), even across assemblies, and per assembly in `data[].warnings` in JSON; it offers only options the validator accepts (set-to-match only for Update/UpdateMultiple steps and images; remove the property, including an explicit null/empty, then list it in `resetFields`; or 2.0). A stored empty value matches; supplied equal-after-normalisation sets match; a field already in `resetFields` is one ordinary change without the guidance; property plus `resetFields` is still rejected; other omitted properties stay advisory; 2.0 is unchanged; incomplete coverage still yields exit 12. 1.0 deploy still preserves the value, exits 0 and lists it under a separate "reported as drift by diff" heading; following the guidance clears it so diff then matches. Help for diff and deploy states the rule. | `PluginDiffReconciliationTests.OmittedOptionalFields_FilteringAttributesIsComparedAsIn142DescriptionIsNot`, `OmittedDescription_AloneIsPreservedNotComparedAndNotDrift`, `RealCommand_Version1UnsetAttributeSet_StoredValueIsDriftWithGuidanceOnStderr`, `RealCommand_Version1AbsentAttributeSets_StoredEmptyIsMatch`, `RealCommand_Version1SetAttributeSets_EqualAfterNormalisationMatch`, `RealCommand_Version1NonUpdateStep_StoredFilteringAttributesIsDriftAndGuidanceOffersOnlyAcceptedOptions`, `RealCommand_Version1ResetFieldsWithStoredValue_IsOneManagedChangeWithoutComparedOmissionGuidance`, `RealCommand_Version1ResetFieldsWithExplicitNullOrEmptyProperty_IsStillRejected`, `RealCommand_TwoDriftingAssemblies_PrintGuidanceOnceWithTheUnionOfOptions`, `RealCommand_Version2SameData_IsUnchangedDriftWithoutLegacyGuidance`, `RealCommand_Version1UnknownPropertyWithComparedOmissionDrift_RemainsIncomplete`, `PluginDiffConsoleStdoutTests.RealCommand_TextMode_ComparedOmissionGuidanceIsOnStderrAndNothingReachesStdout`, `PluginRoundTripConvergenceTests.Version1_ValueThenOmission_ComparedAttributeSetIsPreservedAndDiffReportsDriftWithGuidance`, `PluginRoundTripConvergenceTests.Version1_ResetFields_ClearsComparedAttributeSetAndDiffMatches`, `PluginRoundTripConvergenceTests.Version1_ExplicitNullAttributeSet_FollowingTheGuidanceClearsTheStoredValue`, `DeployReconciliationVerificationTests.Version1_Notice_ListsDiffComparedValuesUnderTheirOwnHeadingWithoutChangingExit`, `PluginsCommandGroupTests.DiffAndDeployHelp_DescribeTheTwoPropertiesAlwaysComparedUnderVersion1` | Passed offline |
| AC-136 | Dry-run text output of `deploy --clean` and `plugins clean` (2.0) lists each planned image deletion and a planned total without deleting; JSON is unchanged. | `Version2_DryRunCleanText_ListsPlannedImageDeletionsWithPlannedCount`, `ActualCleanCommand_DryRunText_ListsEachPlannedImageWithoutDeleting`, `Version2_CleanPlansBeforeWritesAndPrunesOnlyImages` | Passed offline |
| AC-139 | Image name pairing is one ordinal case-insensitive rule across deploy, diff, 2.0 verification, the legacy advisory, cleanup and extraction merge: a stored image differing from the configured one only by case is a modified-image `name` change in diff (not missing plus orphaned), is updated in place by deploy and counted as an update (also in dry-run), converges so diff then matches, keeps its 1.0 preserved-value advisory, and is never deleted by 2.0 `deploy --clean`. Configured names colliding ignoring case are rejected as `Validation.InvalidValue` (exit 3) by deploy, `deploy --clean`, 2.0 `plugins clean`, diff and extraction (first extract, `--force`, JSON output and merge alike, before writing the file) before connecting or any write (including the assembly upload), naming the step and names, and suggesting `imageType: "Both"` for a same-named pre and post image; 1.0 `plugins clean` is unaffected. Stored names colliding with a configured name are incomplete in diff (exit 12, naming the stored names and IDs, the environment and `unregister image <image-id>`); stored names colliding only with each other are ordinary orphans in diff (exit 1); in both cases `deploy --clean` and `plugins clean` refuse before any write (exit 3, both IDs, no deletion). Text-mode deploy shows the reasons for a non-match verification without values. With several matching rows the write updates the exact-case row, otherwise the earliest created, then the lowest ID, and the query requests `createdon`. A case-only rename keeps inherited settings in extraction merge. | `PluginImageNameMatchingTests.CaseOnlyNameDifference_DiffReportsNameChange_DeployUpdatesInPlace_ThenDiffMatches`, `Version2Clean_CaseOnlyNameDifference_IsNeverPlannedForDeletionAndConverges`, `Version1_CaseOnlyNameDifference_PreservedValueAdvisoryStillPairsTheImage`, `ConfiguredNamesCollidingIgnoringCase_AreRejectedBeforeAnyWrite_ByDeployAndDiff`, `StoredNamesCollidingWithAConfiguredName_AreIncompleteWithIds_AndCleanRefusesBeforeAnyWrite`, `StoredNamesCollidingOnlyWithEachOther_AreOrdinaryOrphans_ButCleanupStillRefuses`, `ConfiguredPreAndPostImagesWithOneName_PointToImageTypeBoth`, `Version1PluginsClean_IsNotBlockedByCollidingImageNames_BecauseItNeverPairsImages`, `Version2TextDeploy_IncompleteVerification_ShowsTheReasonsAndPointsToDiff_WithoutValues`, `DiffServiceBackstop_RejectsConfiguredCollisionsWithoutReadingTheEnvironment` (round-trip row store evaluating string conditions case-insensitively, not Dataverse); `PluginRegistrationServiceTests.UpsertImageAsync_SeveralCaseInsensitiveMatches_UpdatesTheExactCaseRowWhateverTheServerOrder`, `UpsertImageAsync_SeveralMatchesWithoutExactCase_UpdatesTheEarliestCreatedAndWritesTheConfiguredName`, `UpsertImageAsync_SeveralMatchesWithoutExactCaseOrCreatedOn_UpdatesTheLowestId`; `PluginExtractionMergeTests.ImageIdentity_CaseOnlyRenameKeepsInheritedResetsAndMetadata`, `ImageIdentity_SeveralCaseVariantsWithoutExactMatchRefuseArbitraryInheritance`, `ExtractedImageNamesCollidingIgnoringCase_AreReportedAgainstTheSourceAttributes`; `ExtractImageNameUniquenessTests.TextMode_CollidingImageNames_RefusedWithoutWritingTheFile`, `JsonMode_CollidingImageNames_ReportsTheErrorInsteadOfTheConfiguration`, `Package_CollidingImageNames_RefusedOnFirstExtract`, `DistinctImageNames_StillExtract` | Passed offline; live behaviour unobserved |
| AC-137 | The 2.0 orphaned-step warning and deploy/clean help name `ppds plugins unregister step <step-id>` (which parses) and state that verification exits 1 until removal. | `OrphanStepWarning_UsesCleanupGuidanceForTheSelectedFileVersion`, `OrphanedStepGuidance_NamesACommandThatParses`, `DeployCleanAndExtractHelp_DescribeVersionsAndSecureConfiguration` | Passed offline |

## CLI Commands

### ppds plugins extract

Extracts plugin metadata from compiled assembly or NuGet package.

```bash
ppds plugins extract MyPlugin.dll -o registrations.json
ppds plugins extract MyPlugin.1.0.0.nupkg -o registrations.json
```

| Option | Description |
|--------|-------------|
| `-o, --output` | Output JSON file path |
| `-s, --solution` | Solution unique name for registration |
| `-f, --force` | Overwrite existing output file |
| `--reference-dir` | Additional directory to search for referenced assemblies (repeatable) |

### ppds plugins deploy

Deploys plugin registrations from configuration file.

```bash
ppds plugins deploy registrations.json
ppds plugins deploy registrations.json --clean --dry-run
```

| Option | Description |
|--------|-------------|
| `--clean` | Version 1: legacy orphan-step cleanup; when a step of the assembly failed, it deletes no steps and names those left in place, also in a dry run. Version 2: prune unlisted owned images on configured steps with explicit complete image lists; retain parent registrations. An orphaned step stays drift (real deploy verification exits 1) until removed with `ppds plugins unregister step <step-id>` (`--force` also deletes its images). |
| `--dry-run` | Preview changes without applying |

### ppds plugins diff

Compares managed registration fields against Dataverse environment state.

```bash
ppds plugins diff --config registrations.json
ppds plugins diff --config registrations.json --include-hidden --output-format json
```

Returns 0 for complete managed match, 1 for complete drift, and 12 for incomplete
comparison (the result is unknown); 2 and the specific error codes are failures. JSON status is in `metadata`; the existing `data` array remains.

### ppds plugins list

Lists registered plugins in the environment.

```bash
ppds plugins list
ppds plugins list --assembly "MyPlugin"
ppds plugins list --package "MyPackage"
```

### ppds plugins register

Imperative registration without a config file. Supports 5 subcommands.

```bash
ppds plugins register assembly <path.dll> [--solution <name>]
ppds plugins register package <path.nupkg> [--solution <name>]
ppds plugins register type <assembly-name-or-id> --typename <type-name> [--solution <name>]
ppds plugins register step <type-name-or-id> --message <message> --entity <entity> --stage <stage> [--event-handler-type pluginType|serviceEndpoint] [--mode] [--rank] [--filtering-attributes] [--name] [--secure-config]
ppds plugins register image <step-name-or-id> --name <name> --type pre|post|both [--attributes]
```

### ppds plugins get

Inspects plugin entities by name or ID.

```bash
ppds plugins get assembly <name-or-id>
ppds plugins get package <name-or-id>
ppds plugins get type <name-or-id>
ppds plugins get step <name-or-id>
ppds plugins get image <name-or-id>
```

### ppds plugins download

Downloads assembly or package binary from Dataverse.

```bash
ppds plugins download assembly <name-or-id> --output <path>
ppds plugins download package <name-or-id> --output <path>
```

| Option | Description |
|--------|-------------|
| `--output, -o` | Output file path |

### ppds plugins update

Modifies existing plugin registrations.

```bash
ppds plugins update assembly <name> <path.dll>
ppds plugins update package <name> <path.nupkg>
ppds plugins update step <step-name-or-id> [--mode] [--stage] [--rank] [--filtering-attributes] [--description] [--can-be-bypassed] [--can-use-readonly] [--invocation-source] [--reset-fields <field>...]
ppds plugins update image <image-name-or-id> [--attributes] [--name] [--type pre|post|both] [--reset-fields <field>...]
```

### ppds plugins unregister

Unregisters plugin components with cascading deletes.

```bash
ppds plugins unregister assembly <id> [--force]
ppds plugins unregister package <id> [--force]
ppds plugins unregister type <id> [--force]
ppds plugins unregister step <id> [--force]
ppds plugins unregister image <id>
```

### ppds plugins clean

Standalone cleanup (separate from `deploy --clean`); the registration file version selects the scope.

- **Missing/1.0:** deletes environment steps that match no configured step (by functional identity), and
  then plugin types that have no configured steps, handle no configured Custom API, are not in
  `allTypeNames` and have no remaining steps.
  Deleting a step also deletes its images and its secure configuration record.
- **2.0:** prunes only owned images that are not listed on configured steps, using the same planner as
  `deploy --clean` (every configured step needs an explicit `images` list; see "Explicit version 2 image
  cleanup"). Steps, types and assemblies are never deleted, and secure configuration is never touched. An
  orphaned step stays drift until removed with `ppds plugins unregister step <step-id>` (`--force` also
  deletes its images).

```bash
ppds plugins clean --config registrations.json
ppds plugins clean --config registrations.json --dry-run
```

| Option | Description |
|--------|-------------|
| `--config` | Path to registrations.json |
| `--dry-run` | Preview without deleting. 1.0 lists the orphaned steps/types it would delete; 2.0 lists each planned image deletion (image name and ID, step identity and ID) and a planned total. JSON lists the plan under `imageCleanup.plan.images`, with `imagesDeleted` counting performed deletes only (0 in a preview). |

### ppds plugins enable / disable

Toggles step enabled state.

```bash
ppds plugins enable <step-name-or-id>
ppds plugins disable <step-name-or-id>
```

### Step and image names

Every command that takes a step or an image by name (`get step`, `get image`, `update step`, `update image`,
`unregister step`, `unregister image`, `enable`, `disable`, and the step of `register image`) also takes its id,
and resolves a name through `IPluginRegistrationService`. A name is matched by Dataverse with an `Equal`
condition on `name`; PPDS compares nothing itself, so case, accents and trailing spaces follow the
environment's comparison rules (usually all ignored), and there is no partial match. One page of matches is
read. A name that matches exactly one record selects it; a name that matches none is not found (exit 6).
A name that matches more than one record is never resolved to the first: the command selects none, changes
nothing and fails with `Validation.InvalidValue` (exit 3). The message lists up to 20 candidate ids, sorted,
with each step's message, table and plugin type, or each image's parent step name and id, then how many
others there are ("more than" when Dataverse reports more matches than the page read), so the user can retry
with an id. The exception's `Context` carries `candidateIds` (the listed ids), `matchCount` and `moreMatches`;
the MCP error result exposes it as `context`, while the CLI's JSON error envelope has no context field.
The CLI refuses damaged record ids before looking up a step or image. The daemon's step and image methods
and the extension's Plugins panel select by id only.

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-141 | A step or image name that matches more than one record is refused with `Validation.InvalidValue` (exit 3) and up to 20 candidate ids (and parent step for images; the rest counted, "more than" past one page; ids also in `Context`) by `get`, `update`, `unregister`, `enable`, `disable` and `register image`, before any write; one match acts on that record, none is not found (exit 6); the name lookup sends one `Equal` condition with no row limit; the daemon methods take ids only; `ppds_plugins_get` refuses the same way (#1714). | `StepImageNameResolutionTests` (each command with two, one and no matches, and `register image` with a step id); `PluginRegistrationServiceTests.GetStepByNameOrIdAsync_NameMatchingTwoSteps_IsRefusedWithEveryCandidateId`, `GetStepByNameOrIdAsync_NameLookup_SendsOneExactNameConditionWithoutRowLimit`, `GetStepByNameAsync_NameMatchingTwoSteps_IsRefusedWithEveryCandidateId`, `GetImageByNameOrIdAsync_NameMatchingImagesOnTwoSteps_IsRefusedWithIdsAndParentSteps`, `GetImageByNameOrIdAsync_NamesDifferingOnlyByCase_AreBothCandidates`, `GetImageByNameOrIdAsync_ById_IsNotSubjectToTheNameRule`, `GetImageByNameOrIdAsync_ManyMatches_ListsTwentyAndCountsTheRest`, `GetImageByNameOrIdAsync_FullPageWithMoreRecords_DoesNotStateATotal`; `PluginReconciliationWriteTests.Rpc_StepOrImageName_IsRejectedBeforeAnyLookupOrWrite`; `PluginsGetToolTests` (step and image by name with two, one and no matches; through the tool, the structured error with `context.candidateIds`) | Passed offline; live behaviour unobserved |

### Assembly, plugin type and package names

Assembly and plugin type names follow the step and image rule above (#2018): one `Equal` condition, one
match selects it, none is not found, and more than one is refused with `Validation.InvalidValue` (exit 3),
the candidate ids (each assembly's version; each plugin type's assembly name and version) in the message and
in `Context`, before any further read or write. This covers `get`, `download`, `update` and `unregister`
for an assembly or type, the assembly of `register type` and of `custom-apis register --assembly`, the type
of `register step`, `data-providers register` and `update`, and `custom-apis set-plugin`, and the daemon's
`plugins/registerAssembly` and `customApis/setPlugin`. `register type`, `register step`,
`custom-apis register --assembly` and `custom-apis set-plugin --plugin` also take an exact record id and refuse damaged ids before lookup.
`custom-apis set-plugin --assembly` narrows the type lookup to types in that assembly, in the query itself. A Custom API
nested under an assembly in a `deploy` configuration looks up its type using the deployed assembly ID,
including when another assembly has the same name. A root-level API searches every assembly and refuses an ambiguous type name.

`plugins register type` looks for the type by name inside its assembly, and `plugins register step` and the
daemon's `plugins/registerStep` look for an existing step by name on its plug-in type. A name two existing
records share there is refused the same way instead of updating the first.

Registering a step or image only ever creates one (#2267). If the event handler already has a step of that name, given
or generated, or the step has an image of that name (ignoring case), `register step`, `register image`,
`plugins/registerStep` and `plugins/registerImage` refuse with `Operation.Duplicate` and the existing id, and write
nothing. `update step` and `update image` change an existing one; `deploy` is the route that can be repeated. It
already refused a type name its assembly holds twice (`Operation.Duplicate`) and matches steps by identity,
not by name.

`deploy`, `diff`, `clean`, `register assembly` and `update assembly` select the registered assembly by
name only: no match creates it (`deploy`, `register assembly`) or reports it missing, one match is the
assembly updated or compared, and more than one is refused before the upload. An update writes only the new content. The version in the file is
not used to choose between them, so while two versions of one assembly are registered side by side these
commands always refuse that name; a single version can still be read, downloaded or unregistered by its id
(`plugins get|download|unregister assembly <id>`). `deploy` reports the refusal for that assembly
(`errorCode` `Validation.InvalidValue`, exit 2) as it reports any per-assembly failure; assemblies earlier
in the same configuration have already been processed.

`ppds_plugins_get` refuses an ambiguous assembly, plugin type or package name the same way. A package name
first matches the unique name, then the display name, as in the CLI; `ppds plugins get package` keeps its
earlier `Operation.Duplicate` refusal.

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-142 | An assembly, plugin type or (MCP) package name that matches more than one record is refused with `Validation.InvalidValue` (exit 3; per assembly with exit 2 in `deploy`), candidate ids with assembly versions in message and `Context`, before any write, by every command and daemon method that takes one; one match acts on it, none is not found; `custom-apis set-plugin --assembly` and a deploy configuration's nesting narrow the type lookup to that assembly; `register type`, `register step` and `plugins/registerStep` refuse a type or step name shared within the assembly or type (#2018). | `AssemblyTypeEndpointNameResolutionTests` (each assembly and type command with two, one and no matches; `diff`, `deploy` with and without dry run, `clean`; deploy Custom API lookup); `PluginRegistrationServiceTests.UpsertStepAsync_LegacyNullIdentity_NameSharedByTwoSteps_IsRefusedAndNothingIsWritten`, `UpsertPluginTypeAsync_NameSharedByTwoTypesInTheAssembly_IsRefusedAndNothingIsWritten`; `PluginReconciliationWriteTests.Rpc_RegisterAssembly_NameMatchingTwoAssemblies_IsRefusedBeforeAnyWrite`, `Rpc_RegisterAssembly_NameMatchingOneOrNoAssembly_UpdatesItOrCreatesOne`, `Rpc_RegisterStep_NameSharedByTwoStepsOnTheType_IsRefusedWithCandidatesBeforeAnyWrite`, `Rpc_SetPlugin_AmbiguousPluginTypeName_IsReportedWithItsCodeAndCandidates`; `CustomApiServiceTests.SetPlugin_*`; `PluginsGetToolTests` (assembly, type and package by name with two, one and no matches) | Passed offline; live behaviour unobserved |
| AC-144 | `register step`, `register image`, `plugins/registerStep` and `plugins/registerImage` never change an existing record: a taken step name (given or generated) or image name (ignoring case) is refused with `Operation.Duplicate` and the existing id, before any write. A `--solution` that does not exist or is managed is refused before the step or its secure configuration is written; `register image` has no `--solution`. `update step` and `update image` take `--reset-fields`, and `update image` takes `--type` (#2267). | `AssemblyTypeEndpointNameResolutionTests.RegisterStep_ExistingName_IsRefusedWhetherGivenOrGenerated`; `PluginRegistrationServiceTests.UpsertImageAsync_CreateOnly_RefusesATakenNameAndWritesNothing`; `PluginReconciliationWriteTests.Rpc_RegisterStep_NameThatExists_IsRefusedWithItsCodeBeforeAnyWrite`, `Rpc_RegisterImage_NameThatExists_IsRefusedWithItsCodeBeforeAnyWrite`; `PluginReconciliationWriteTests.RegisterStep_SolutionThatCannotTakeIt_IsRefusedBeforeAnyWrite`; `UpdateReplacesRegisterTests` | Passed offline; the refusals also in a development environment |

---

## RPC Surface

RPC endpoints support the Extension panel and other RPC clients. All endpoints use the `plugins/` namespace.

### Browsing Endpoints

| Method | Parameters | Returns |
|--------|-----------|---------|
| `plugins/list` | `assembly?`, `package?`, `includeHidden?`, `includeMicrosoft?` | Full hierarchy: assemblies, packages, types, steps, images |
| `plugins/get` | `type` (assembly\|package\|type\|step\|image), `id` | Detailed info for specific entity |
| `plugins/messages` | `filter?` | Available SDK messages for step registration |
| `plugins/entityAttributes` | `entityLogicalName` | Entity attributes for filtering attributes picker and image attributes |

### Mutation Endpoints

| Method | Parameters | Returns |
|--------|-----------|---------|
| `plugins/registerAssembly` | `name` or `id` (not both), `content` (base64 DLL), `solutionName?`. `name` creates or updates the assembly with that name; `id` replaces the content of that one assembly, never looked up by name, and refuses a file whose assembly name is not the record's name or a package-owned assembly | `{ id }` |
| `plugins/registerPackage` | `name` (root .nuspec ID) or `id` (not both), `content` (base64 .nupkg), `solutionName?`. `id` replaces the content of that one package, never creates one, and refuses a package whose stored artifact has another .nuspec ID | `{ id }` |
| `plugins/registerStep` | `eventHandlerId`, `eventHandlerType` (pluginType\|serviceEndpoint), step config fields, `secureConfiguration?` | `{ id }` |
| `plugins/registerImage` | Image config fields | `{ id }` |
| `plugins/updateStep` | `id`, update fields | Success |
| `plugins/updateImage` | `id`, update fields | Success |
| `plugins/toggleStep` | `id`, `enabled` (bool) | Success |
| `plugins/unregister` | `type`, `id`, `force?` | `UnregisterResult` |
| `plugins/downloadBinary` | `type` (assembly\|package), `id` | Base64 content + filename |

---

## Extension Surface

### PluginsPanel

The Extension provides a single webview panel (`PluginsPanel extends WebviewPanelBase`) that serves as the shared container for all plugin-related entities. The panel hosts node types from multiple domain specs: plugin assemblies/types/steps/images (this spec), service endpoints/webhooks ([service-endpoints.md](./service-endpoints.md)), custom APIs ([custom-apis.md](./custom-apis.md)), and data providers ([data-providers.md](./data-providers.md)).

**Command:** `ppds.openPlugins` / "Plugins"

### Layout

```
┌─────────────────────────────────────────────────────────┐
│ [Assembly ▾] [🔍 Search...] [⊞] [⊟] [↻]               │
│ [☐ Hide hidden] [☐ Hide Microsoft]                      │
├─────────────────────────────────────────────────────────┤
│ ▼ 📦 MyPlugin.Package (1.0.0)                           │
│   ▼ ⚙️ MyPlugin.dll (1.0.0.0)                           │
│     ▼ 🔌 MyPlugin.AccountHandler                        │
│       ▶ ⚡ Create of account (PreOp, Sync) ✓            │
│       ▶ ⚡ Update of account (PostOp, Async) ✗          │
│     ▶ 🔌 MyPlugin.ContactHandler                        │
│   ⚙️ StandalonePlugin.dll (2.0.0.0)                     │
│ ▼ 🌐 My Webhook                                         │
│   ⚡ Update of account (PostOp, Async)                   │
│ 📨 myorg_ApproveInvoice                                  │
│ 🗃️ Virtual Data Source                                   │
├─────────────────────────────────────────────────────────┤
│ ▼ Details                                                │
│ Name:    Create of account                               │
│ Stage:   PreOperation    Mode: Synchronous               │
│ Rank:    1               Enabled: Yes                    │
│ Entity:  account         Message: Create                 │
│ ...                                                      │
└─────────────────────────────────────────────────────────┘
```

### View Modes

| Mode | Root nodes | Hierarchy |
|------|-----------|-----------|
| **Assembly** (default) | Packages, standalone assemblies, service endpoints and webhooks, custom APIs, data sources | Package → Assembly → Type → Step → Image; Endpoint → Step → Image |
| **Message** | Messages, then endpoints, custom APIs and data sources | Message → Table → Step → Image |
| **Entity** | Tables, then endpoints, custom APIs and data sources | Table → Message → Step → Image |

The Message and Entity views group every step, including steps on service endpoints, by the message and table in the daemon's answer, never by the step's name. A step without a table is under "Global (no entity)".

### Tree Behavior

- **Loading**: `plugins/list` returns the whole tree, images and endpoint steps included. Expanding a node reads nothing. Refresh, a save and a new environment read it again; the same environment keeps the tree, the expanded nodes and the selection on screen meanwhile.
- **Failures**: a failed load replaces the tree with the reason and a Retry button. Every other failure is a message above the tree, which stays as it is.
- **Virtual scrolling**: only the rows in view are drawn (30 px rows, 10 extra on each side).
- **Node states**: disabled steps are marked, and managed items show `(managed)`.
- **Detail**: selecting a node reads its record. Custom API parameters, data sources and data providers show the values from the list.

### Toolbar

Refresh, Expand All, Collapse All, search (opens the parents of a match), the three views, Hide Disabled (steps), Hide Microsoft (`Microsoft.*` assemblies except `Microsoft.Crm.ServiceBus`, and `mspp_microsoft*` packages), the environment picker and the Register menu. In a narrow panel the toolbar wraps.

### Actions

| Action | Node types | Where |
|--------|-----------|-------|
| Register Step | Type, service endpoint, webhook | Register menu, right-click |
| Register Image | Step | Register menu, right-click |
| Update Assembly / Package Binary | Assembly, package | Register menu |
| Register Webhook, Register Service Endpoint | None needed | Register menu |
| Update | Step, image, webhook, queue, topic, event hub | Detail pane, right-click |
| Enable / Disable | Step | Right-click → `plugins/toggleStep` |
| Unregister | Package, assembly, type, step, image, service endpoint, custom API | Right-click → `plugins/unregister` (`serviceEndpoints/unregister`, `customApis/unregister` for those nodes), never with `force` |
| Download Binary | Assembly, package | Right-click → `plugins/downloadBinary`, then a save dialog |

The panel shows custom APIs, data sources and data providers. They are registered and changed with the CLI. A managed step or image that is not customizable has no Update form.

**Where a write goes.** The panel tags the tree, each record it reads and each form with the environment and profile they were read from. A write is refused before anything is sent when the panel is in another environment or profile by then. Every write asks for a confirmation that names the environment and profile, and goes to exactly those, whatever the panel moves to meanwhile. Its outcome is always reported: in the form or the tree, or as a notification naming the environment when a write succeeds after the panel has moved. The page is kept while another editor tab is in front, with any form in it.

The right-click actions are the `ppds.pluginTree*` commands, which the Command Palette hides. The node's `data-vscode-context` carries its panel's id, environment and profile. The command runs in that panel, whichever is active; when the panel has been closed or has moved, nothing is sent. Unregistering an assembly also deletes its plug-in types (the daemon refuses it while they have steps), and the confirmation says so. A has-children refusal is shown in the panel's own words, chosen by its error code.

### Forms

A form stays open until the service accepts the write. A refusal is shown in it, with everything that was typed still there. An edit form sends only the values that were changed; clearing an optional value sends its name in `resetFields`. When another write ends after an edit form's record was read, that form can only be closed and opened again.

Step form:

| Field | On update | Notes |
|-------|-----------|-------|
| Message, Table, Secondary Table | Read-only | A blank table registers the step for every table |
| Step Name | Yes | Blank on registration: the service names the step |
| Description | Yes | |
| Stage | Yes | PreValidation (default), PreOperation, PostOperation |
| Mode | Yes | Asynchronous only with PostOperation. Steps on a queue, topic or event hub are always asynchronous |
| Execution Order | Yes | Default 1 |
| Filtering Columns | Yes | Update and UpdateMultiple only |
| Deployment | Yes | ServerOnly (default), Offline, Both |
| Unsecure Configuration | Yes | |
| Secure Configuration | No | Never read back; an update says that one is stored and keeps it |
| Delete job when it succeeds | Yes | Asynchronous only; changing to synchronous turns it off |
| Can Be Bypassed, Can Use Read-Only Connection | When the environment returns the value | Defaults: on, off |

Image form: Pre, Post or both, name, entity alias (default: the name), columns (blank for all), description and message property name (default: from the step's message).

**Pickers.** The Register Step form suggests messages and tables while the person types. *Choose Columns* on both forms lists the columns of the step's table to tick; it leaves out columns that Dataverse derives from another one, such as a lookup's name. The lists come from the form's own environment and profile (`loadChoices`, answered by `choicesLoaded`), and are read again after the tree is. They only help fill a field in: what is typed is what is saved, and a list that cannot be read says why without blocking the form.

### Message Protocol

`src/panels/webview/shared/plugin-messages.ts` defines every message. Each write has its own message with its own fields. `pluginWrites.ts` maps each one to the daemon's named parameters in `types.ts`, so a form, message or method that changes alone fails the type check. `tests/fixtures/rpc-contracts/extension-plugin-requests.json` lists every parameter the panel can send; tests on both sides compare it with the client and with the daemon's handlers.

---

## MCP Surface

Read-only tools for AI-assisted plugin browsing. Mutation operations are intentionally excluded — plugin registration should happen with a human in the loop.

### Tools

| Tool | Parameters | Returns |
|------|-----------|---------|
| `plugins_list` | `assembly?`, `package?`, `includeHidden?`, `includeMicrosoft?` | Full hierarchy |
| `plugins_get` | `type`, `nameOrId` | Detailed entity info |

---

## Error Handling

### Error Types

| Error | Condition | Recovery |
|-------|-----------|----------|
| `Plugin.AssemblyNotFound` | Assembly ID doesn't exist | Verify ID with `list` command |
| `Plugin.UserNotFound` | Impersonation user doesn't exist | Check RunAsUser domain/email |
| `Plugin.ImageNotSupported` | Message doesn't support images | Only use images for Create/Update/Delete/etc. |
| `Plugin.CascadeConstraint` | Children exist on unregister | Use `--force` flag |

### Recovery Strategies

- **Assembly not found**: Use `ppds plugins list` to get valid IDs
- **Cascade constraint**: Add `--force` to unregister children first
- **Drift detected**: Review `plugins diff --config <file>` coverage and use the matching registration contract. Ordinary deployment reports extra images without pruning them. Version 2 cleanup requires explicit complete image lists and prunes only owned images on configured steps; version 1 keeps legacy cleanup. `--clean` is not a whole-registration sync guarantee.

### Deployment diagnostics and cancellation

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-66 | A later deployment failure preserves earlier per-step errors in structured output; secondary-only message-filter diagnostics do not name an empty primary entity | `PluginReleaseRegressionTests.Deploy_DoubleFault_PreservesBothStepErrorsAndDeletesNothing`, `MissingFilter_DescribesOnlySpecifiedEntities` | ✅ |
| AC-67 | Diff passes cancellation through every asynchronous registration lookup and stops enumerating configured/existing steps and images after cancellation | `PluginReleaseRegressionTests.Diff_PreCancelled_DoesNotLookUpAssembly`, `Diff_CancellationDuringStepLookup_StopsOtherTypes`, `Diff_PassesTokenToMessageFilterAndImageLookups` | ✅ |
| AC-68 | The deploy/diff propagation wait has a configurable 90-second default deadline and retains elapsed time, attempts, and last command output on timeout; caller cancellation is distinct | `PropagationWaitTests.Poll_DeadlineRetainsLastResultAndAttempts`, `Poll_DeadlineCancelsInFlightCommand`, `Poll_CommandTimeoutRetainsDiagnostics`, `Poll_CallerCancellationRemainsCancellation`, `TimeoutConfiguration_IsBounded`, `TimeoutConfiguration_RejectsInvalidValues` | ✅ |
| AC-69 | Destructive CLI fixture tests clean only the declared `PPDS.LiveTests.Fixtures` registrations using an empty types/allTypeNames config, reject unexpected inventory before mutation, require successful cleanup and structured zero-registration readback, retain the assembly, and preserve the primary failure when cleanup also fails | `PluginFixtureCleanupTests.Cleanup_UsesOnlyEmptyFixtureConfigAndPinnedTarget`, `Cleanup_RejectsForeignInventoryBeforeMutation`, `Cleanup_RejectsFailureAndResidualRegistrations`, `Run_PreservesPrimaryFailureAndReportsCleanupFailure`, `Run_PreservesPrimaryEvenWhenCleanupReportingFails` | ✅ |
| AC-70 | Plugin fixture cleanup accepts only object JSON envelopes reporting success, disposes parsed responses when validation fails, rejects non-object inventory before mutation, and preserves the original test failure if teardown receives a non-object response | `PluginFixtureCleanupTests.Cleanup_RejectsNonObjectInventoryBeforeMutation`, `Run_PreservesPrimaryFailureWhenCleanupInventoryIsNotObject` | ✅ |
| AC-71 | Deploy dry-run reads image inventory for matched existing steps in both package and assembly paths, counts existing images as updates and new images as creates, never queries placeholder step IDs or mutates registrations, and fails or cancels when image inventory cannot be read | `DeployPreviewTests.DryRun_ExistingAndNewImages_ReportsAccurateCountsWithoutWrites`, `DryRun_NewSteps_DoesNotReadImagesForPlaceholderIds`, `DryRun_ImageLookupFailure_DoesNotReportSuccessfulPlan`, `DryRun_ImageLookupCancellation_StopsPreview` | ✅ |
| AC-72 | Deploy dry-run distinguishes reusing an existing type from registering a new type while keeping its summary counters scoped to steps and images | `DeployPreviewTests.DryRun_TypePreview_DistinguishesNewAndExistingTypes` | ✅ |
| AC-144 | Deploy and its dry-run never end in success with part of the file not deployed: a step whose message Dataverse does not have fails; a Custom API nested under a single assembly registers its plug-in type there when it is missing, and any other Custom API whose type is not registered fails with `CustomApi.PluginTypeNotFound`. Dry-run accepts a type the same deployment registers. A failed step stops the version 1 `--clean` from deleting steps, and `plugins clean` keeps the type of a configured Custom API (#1517). | `DeploySkipsNothingTests`, `Deploy_Clean_DeletesNoStepWhenAStepFailed`, `CleanAssemblyAsync_KeepsTheTypeOfAConfiguredCustomApi`, `Deploy_NestedApiUsesOnlyItsAssemblyId_WhenASameNamedSiblingHasTheType` | Passed offline |
| AC-145 | A file that updates an assembly by name (`register assembly`, `update assembly`, `deploy`, `plugins/registerAssembly`) must be the .NET assembly of that name; another file is refused with `Validation.InvalidValue`, naming both, before any write. `deploy` checks new assemblies too, before connecting, because Dataverse creates an assembly under the name in the file, not the name sent (#2286). A refusal by Dataverse of an assembly or package upload is reported as `Plugin.UploadRefused` with its reason and without ids, also over RPC; throttling keeps its own error, and an assembly's `PublicKeyToken` in the reason is not taken for a sign-in failure (#2162). | `PluginUploadRefusalTests`, `AuthenticationErrorDetectorTests`, `DeploySkipsNothingTests.FileOfAnotherAssembly_IsRefusedBeforeConnecting`, `PluginAssemblyUpdateByIdTests`, `Rpc_RegisterUpload_ByName_PassesTheReasonDataverseGaveOn` | Passed offline |
| AC-146 | A file with a Custom API deploys repeatedly. Before the first write, deploy and its dry-run compare each Custom API with the registered one of the same unique name. Unchanged values are not written. The name, display name, description, private flag, privilege and plug-in type of a Custom API, and the name, display name and description of a parameter, are updated in place; new parameters are added; a registered parameter that is not in the file is kept and reported. A change Dataverse cannot make (unique name, binding, function flag, processing step type; a parameter's type, table or optional flag), an unknown value or a repeated name is refused with `CustomApi.ValidationFailed`, naming every such value, and nothing is written (#2313). `Input` registers a request parameter and `Output` a response property (#2315). | `DeploySkipsNothingTests` | Passed offline |
| AC-73 | Configuration parsing retains supplied/omitted/null distinctions for managed optional step/image fields; legacy v1 omitted optional fields preserve existing rows and report unmanaged, while v2 applies declared nonsecret defaults; explicit resets follow the selected contract. | `JsonPresence_RoundTripPreservesResetAndOmission_ExcludesSecurePlaintext`, `DeployOmission_DoesNotWriteOptionalFields`, `OmittedOptionalFields_PreserveAndDoNotCompare`, `VersionTwo_OmissionAndNullReconcileDeclaredDefaults` | ✅ |
| AC-74 | Deploy sends explicit clears for CallingUser impersonation, filtering attributes, ordinary descriptions/configuration and image all-attributes intent; explicit async false and nullable boolean default resets are real writes; server failures and cancellation retain accurate partial outcomes. | `Step_ExplicitReset_WritesNullsAndFalse`, `Image_ExplicitReset_WritesNulls`, `ExplicitNullableBooleanNulls_ResetToDocumentedDefaults`, `DeployFollowOnFailure_CountsAcknowledgedRow_AndCancellationRetainsPreviousAssembly` | ✅ |
| AC-75 | One Application Service normalization path canonicalizes accepted enums, attribute sets, message-specific image defaults and user selectors for deploy/preview/diff; user resolution requires a unique stable ID and rejects missing/ambiguous/unsupported System shorthand. | `NormalizationAndIdentity_UseSameAliasesAndAttributeSets`, `UserResolution_RejectsAmbiguousAndMissing_ValidatesGuid_WithCancellation`, `UnsupportedSystemSelector_RejectsBeforeAnyWrite` | ✅ |
| AC-76 | Partial CLI/register and RPC callers preserve omitted and legacy null/empty placeholders; established Update empty description/filtering/image attributes remain clears. Explicit resets are validated, supplied booleans retain false, and CallingUser clears identity without erasing unrelated unsupported fields. | `PartialUpsert_PreservesFlagsStateModeRankAndImageOverrides`, `PartialUpdate_ResetIntentClearsOnlyRequestedFields`, `RpcLegacyPositionalArray_PreservesExplicitTargetAndProfile`, `RpcUpdateStep_EmptyStageAndModePreservePreOperationWithoutWrites`, `Compatibility_UpdateStep_EmptyDescriptionWritesExactEmpty`, `Compatibility_UpdateImage_EmptyAttributesWritesExactEmpty` | ✅ |
| AC-77 | Extraction, schema and explicit output serialization preserve versioned default/reset intent. V1 retains optional annotation overlays; v2 fresh source defaults are authoritative and do not inherit prior optional values/reset lists. | `Extraction_PreservesExplicitDefaultsAndResets_WithoutResurrectingMergedValues`, `ResetAndFreshValuePrecedence_SurvivesMerge`, `CanonicalIdentityAliases_MergeEquivalentSettings`, `MalformedExistingJson_ReturnsSafeValidationError`, `ExtractionVersion_ControlsLegacyOverlayAndResetInheritance` | ✅ |
| AC-78 | Comparison reads every managed nonsecret step/image field with nullable capability-aware DTOs; unreadable or unsupported requested fields cannot default into a clean match. | `ListReads_AllManagedNonsecretColumns_MapsValuesAndPages`, `MissingNonnullableReadValues_AreUnavailable_NotAssumedDefaults`, `UnavailableManagedField_IsIncompleteRatherThanEqualDefault` | ✅ |
| AC-79 | Application-service drift uses the shared managed-state normalizer and functional identity, compares all requested applicable nonsecret settings and retains cancellation; missing/orphaned rows remain visible. | `ManagedProperties_ReportDifferences`, `ManagedFieldEquality_IsCheckedAndComplete`, `RealCommand_EachManagedFieldDifference_ReportsExpectedActualAndDriftExit`, `IdentityAliases_UseSharedCanonicalState`, `DuplicateImageNames_RetainMissingOrphanedAndUniqueImageDrift` | ✅ |
| AC-80 | Comparison reports checked, intentionally unmanaged, unsupported/unverifiable fields and excluded records; unknown supplied registration properties cannot be silently verified, while documented metadata is outside server equality. | `KnownMetadataAndScope_DoNotInventServerEquality`, `UnavailableManagedField_IsIncompleteRatherThanEqualDefault`, `IdentityCollision_IsIncompleteEvenWhenPositionalPairsMatch` | ✅ |
| AC-81 | Secure null/omission preserves and is visibly excluded; a supplied secure value is listed as excluded and not compared, never verified by reference presence, and never makes the comparison incomplete; secret values/hashes and unsecure configuration contents are absent from comparison output. | `SecureConfig_NullPreserves_EmptyStringWritesWithoutRetrievingValue`, `SecureConfiguration_SuppliedOrOmitted_IsExcludedWithoutMakingComparisonIncomplete`, `RealCommand_SuppliedSecureConfiguration_DoesNotChangeStatusOrExit`, `RealCommand_UnsecureChange_RedactsAllOutput` | ✅ |
| AC-82 | Profile-free actual command JSON/text paths return 0 only for complete matching managed comparisons, 1 for completed drift and 12 (`ExitCodes.Incomplete`) for incomplete comparison including drift plus unknown coverage; existing specific errors retain their codes. | `RealCommand_JsonAndExitCode_ReportTruthfulStatus`, `RealCommand_TextMatch_DoesNotClaimWholeEnvironmentEquality`, `RealCommand_SpecificErrorsRetainPrecedence`, `RealCommand_UnexpectedFailure_ExitsFailureNotIncomplete` (real failure still exits 2) | ✅ |
| AC-83 | Paged comparison inventory reports total/hidden/excluded counts and offers a reversible include-hidden read option; visibility does not authorize new writes or deletes. | `ListReads_AllManagedNonsecretColumns_MapsValuesAndPages`, `HiddenInventory_IsCountedAndReversibleWithoutWrites`, `RealCommand_IncludeHidden_ReversesReadExclusion` | ✅ |
| AC-84 | Ordinary comparison reports retained-step extra images without independently deleting them. Version 1 cleanup retains its legacy contract; explicit version 2 image pruning is separately scoped below. No assembly/package/solution/Custom API equality is claimed. | `ExtraImages_AreDriftWithoutIndependentDeletion`, `KnownMetadataAndScope_DoNotInventServerEquality` | ✅ |
| AC-85 | Preview and real deploy consume equivalent normalized intent, skip placeholder reads and remain cancellation-aware; offline request assertions are distinguished from untested native server persistence/convergence. | `DeployUserPreflight_FailureBeforeArtifactUpload_ForPreviewAndReal`, `UserPreflight_ValidatesAllAssembliesWithoutMutation_PropagatesCancellation`, `DryRun_NewSteps_DoesNotReadImagesForPlaceholderIds`, `DryRun_ImageLookupCancellation_StopsPreview` | ✅ |
| AC-86 | Extension forms send only what was changed, name the optional values that were cleared, keep explicit false and exact configuration text, never send a secure configuration on update, and send only parameters the daemon declares. | `pluginFormFields.test.ts`, `pluginsPanelWrites.test.ts`, `pluginRpcContract.test.ts`, `ExtensionRpcContractTests.Handler_DeclaresEverySentParam_AndEveryRequiredParamIsSent` | ✅ |

The live `Diff_AfterDeploy_ShowsNoDrift` assertion uses this tested wait helper and
prints last exit/stdout/stderr with elapsed time and attempt count. Its timeout is
configured by `PPDS_TEST_PROPAGATION_TIMEOUT_SECONDS` (1–900, default 90).
Offline helper validation is not a claim that a credentialed deploy/diff roundtrip ran.

The five destructive deploy/diff/clean CLI tests share fixture teardown. It removes
only the two declared fixture types, their matching steps and images after checking
the complete hidden-inclusive inventory. Cleanup uses a separate empty config,
requires zero exit plus successful JSON, and verifies zero remaining types/steps in
a fresh structured list. The assembly record is deliberately retained, including
when it predated the test; these tests never unregister an assembly or expand
dependencies. Cleanup uses a three-minute cancellation deadline, does not retry an
uncertain mutation, and reports cleanup failure without replacing the original test
failure. The existing CLI runner waits for a killed process to exit, so this deadline
is not a guarantee of a three-minute wall-clock completion time.
The fixture must not be modified concurrently by another run or user.

### Edge Cases

| Scenario | Expected Behavior |
|----------|-------------------|
| Empty registrations.json | No-op, no error |
| Duplicate step names | Each gets unique GUID |
| Missing FilteringAttributes | Triggers on any attribute change |

---

## Design Decisions

### Why Attribute-Based Registration?

**Context:** Traditional plugin registration requires manual configuration in Plugin Registration Tool or deployment XML.

**Decision:** Use C# attributes to define registration inline with plugin code.

**Alternatives considered:**
- XML configuration files: Rejected—separate from code, easy to get out of sync
- Plugin Registration Tool: Rejected—manual, not automatable
- CRM Package Deployer: Rejected—heavyweight for plugin-only scenarios

**Consequences:**
- Positive: Single source of truth, version-controllable, type-safe
- Positive: IntelliSense support in IDE
- Negative: Requires reference to PPDS.Plugins assembly

### Why MetadataLoadContext for Extraction?

**Context:** Need to read custom attributes from plugin assemblies.

**Decision:** Use `System.Reflection.MetadataLoadContext` instead of `Assembly.LoadFrom`.

**Alternatives considered:**
- `Assembly.LoadFrom`: Rejected—loads executable code, requires all dependencies
- Mono.Cecil: Rejected—additional dependency, more complex API

**Consequences:**
- Positive: No code execution (security)
- Positive: No dependency resolution needed
- Negative: Cannot access attribute constructors' computed values

### Why Upsert Semantics?

**Context:** Deploying same configuration multiple times should be safe.

**Decision:** Check existence by name, update if exists, create if not.

**Alternatives considered:**
- Delete-and-recreate: Rejected—loses GUIDs, breaks references
- Create-only: Rejected—fails on re-deployment

**Consequences:**
- Positive: Idempotent deployments, safe for CI/CD
- Positive: Preserves entity GUIDs across deployments
- Negative: Slight overhead for existence check

### Why NuGet Package Support?

**Context:** Modern .NET development uses NuGet for package distribution.

**Decision:** Support extracting plugins directly from .nupkg files.

**Alternatives considered:**
- Require extracted DLLs only: Rejected—extra step for developers

**Consequences:**
- Positive: Single-file deployment artifact
- Positive: Version metadata from .nuspec
- Negative: Temporary extraction to filesystem

---

## Extension Points

### Adding a New SDK Message

No code changes required—just use the message name in `PluginStepAttribute.Message`:

```csharp
[PluginStep(Message = "CustomMessage", EntityLogicalName = "account", Stage = PluginStage.PostOperation)]
```

### Adding Custom Extraction Logic

Extend `AssemblyExtractor` to read additional metadata:

1. **Add property to config model** in [`PluginRegistrationConfig.cs`](../src/PPDS.Cli/Plugins/Models/PluginRegistrationConfig.cs)
2. **Extract in MapStepAttribute** at [`AssemblyExtractor.cs:126-204`](../src/PPDS.Cli/Plugins/Extraction/AssemblyExtractor.cs#L126-L204)

---

## Configuration

### registrations.json Schema

```json
{
  "version": "1.0",
  "generatedAt": "2026-01-28T00:00:00Z",
  "assemblies": [
    {
      "name": "MyPlugin",
      "type": "Assembly",
      "path": "./bin/Release/MyPlugin.dll",
      "solution": "MySolution",
      "allTypeNames": ["MyPlugin.AccountHandler", "MyPlugin.ContactHandler"],
      "types": [
        {
          "typeName": "MyPlugin.AccountHandler",
          "steps": [
            {
              "message": "Update",
              "entity": "account",
              "stage": "PostOperation",
              "mode": "Synchronous",
              "executionOrder": 1,
              "filteringAttributes": "name,telephone1",
              "deployment": "ServerOnly",
              "runAsUser": "CallingUser",
              "canBeBypassed": true,
              "canUseReadOnlyConnection": false,
              "invocationSource": "Parent",
              "enabled": true,
              "images": [
                {
                  "name": "PreImage",
                  "imageType": "PreImage",
                  "attributes": "name,telephone1"
                }
              ]
            }
          ]
        }
      ]
    }
  ]
}
```

### Config Model Types

All config types include `ExtensionData` (Dictionary\<string,JsonElement\>?) for round-trip JSON preservation of unknown properties. Source: [`PluginRegistrationConfig.cs`](../src/PPDS.Cli/Plugins/Models/PluginRegistrationConfig.cs).

**PluginRegistrationConfig** (5 properties):

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `$schema` | string? | null | JSON schema reference |
| `version` | string | "1.0" | Schema version |
| `generatedAt` | DateTimeOffset? | null | Generation timestamp (Zulu time) |
| `assemblies` | List | [] | Plugin assembly configurations |
| `ExtensionData` | Dictionary? | null | Round-trip preservation |

Also provides `Validate()` method to check all steps have valid execution order.

**PluginAssemblyConfig** (10 properties):

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `name` | string | "" | Assembly name (without extension) |
| `type` | string | "Assembly" | "Assembly" or "Nuget" |
| `path` | string? | null | Relative path to DLL |
| `packagePath` | string? | null | Relative path to .nupkg |
| `packageContentSha256` | string? | null | SHA-256 of the extracted package snapshot for portable deploy preflight |
| `solution` | string? | null | Solution unique name |
| `allTypeNames` | List\<string\> | [] | All type names (for orphan detection during --clean) |
| `types` | List | [] | Plugin type configurations |
| `customApis` | List? | null | Custom APIs owned by this assembly |
| `ExtensionData` | Dictionary? | null | Round-trip preservation |

**PluginTypeConfig** (3 properties):

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `typeName` | string | "" | Fully qualified type name |
| `steps` | List | [] | Step registrations |
| `ExtensionData` | Dictionary? | null | Round-trip preservation |

**PluginStepConfig** (22 properties + 2 constants):

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `name` | string? | null | Display name (auto-generated: "{Type}: {Message} of {Entity}") |
| `message` | string | "" | SDK message (Create, Update, Delete, etc.) |
| `entity` | string | "" | Primary entity logical name ("none" for global) |
| `secondaryEntity` | string? | null | Secondary entity for relationship messages |
| `stage` | string | "" | PreValidation, PreOperation, or PostOperation |
| `mode` | string | "Synchronous" | Synchronous or Asynchronous |
| `executionOrder` | int | 1 | Priority (1-999999, lower = first) |
| `filteringAttributes` | string? | null | Comma-separated triggering attributes |
| `unsecureConfiguration` | string? | null | Plain-text config for plugin constructor |
| `secureConfiguration` | string? | null | Write-only secure config (set during registration, cannot be read back) |
| `deployment` | string? | null | ServerOnly, Offline, or Both |
| `runAsUser` | string? | null | CallingUser, System, GUID, domain, or email |
| `enabled` | bool | true | Register but disable if false |
| `description` | string? | null | Step description metadata |
| `asyncAutoDelete` | bool? | null | Auto-delete async job on success |
| `canBeBypassed` | bool? | null | Whether step can be bypassed (default: true) |
| `canUseReadOnlyConnection` | bool? | null | Whether step can use read-only DB connection |
| `invocationSource` | string? | null | Parent or Child pipeline invocation |
| `stepId` | string? | null | ID for associating images with steps |
| `images` | List | [] | Image configurations |
| `ExtensionData` | Dictionary? | null | Round-trip preservation |

Constants: `MinExecutionOrder = 1`, `MaxExecutionOrder = 999999`

**PluginImageConfig** (7 properties):

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `name` | string | "" | Image key in PreEntityImages/PostEntityImages |
| `imageType` | string | "" | PreImage, PostImage, or Both |
| `attributes` | string? | null | Comma-separated attributes (null = all) |
| `entityAlias` | string? | null | Entity alias (defaults to name) |
| `description` | string? | null | Image documentation |
| `messagePropertyName` | string? | null | Override auto-inferred message property |
| `ExtensionData` | Dictionary? | null | Round-trip preservation |

---

## Acceptance Criteria

| ID | Criterion | Status |
|----|-----------|--------|
| AC-01 | Extracting assembly with PluginStepAttribute produces valid JSON including Deployment, RunAsUser, CanBeBypassed, CanUseReadOnlyConnection, InvocationSource | ❌ |
| AC-02 | Extracting assembly with PluginImageAttribute produces JSON including Description and MessagePropertyName | ❌ |
| AC-03 | Deploying configuration creates PluginAssembly in Dataverse | ✅ |
| AC-04 | Version 1 deployment with `--clean` retains legacy orphan-step cleanup; version 2 uses the image-only contract below | ✅ |
| AC-05 | Re-deploying same configuration is idempotent | ✅ |
| AC-06 | `ppds plugins enable <step>` sets StateCode=Enabled | ❌ |
| AC-07 | `ppds plugins disable <step>` sets StateCode=Disabled | ❌ |
| AC-08 | Secure configuration is set during step registration (CLI `--secure-config`, RPC `secureConfiguration` param) but not returned in queries | ❌ |
| AC-09 | Extension: PluginsPanel loads tree with packages, assemblies, types, steps, images | ✅ |
| AC-10 | Extension: Three view modes (Assembly, Message, Entity) group by each step's own message and table | ✅ |
| AC-11 | Extension: Step form validates async requires PostOperation | ✅ |
| AC-12 | Extension: Enable/disable step shows the new state once the service accepts it | ✅ |
| AC-13 | Extension: Unregister asks for confirmation and never cascades | ✅ |
| AC-14 | Extension: the Register Step form suggests messages and tables, and the step and image forms list the columns of the step's table; a list comes only from the form's environment and profile, and a field can always be typed (`pluginChoices.test.ts`, `pluginsPanelWrites.test.ts`) | ✅ |
| AC-15 | Extension: Virtual scrolling handles 1000+ nodes without lag | ❌ |
| AC-16 | Extension: Search filters tree and expands matching branches | ✅ |
| AC-21 | MCP: `plugins_list` returns full hierarchy | ❌ |
| AC-22 | MCP: `plugins_get` returns detailed entity info | ❌ |
| AC-23 | RPC: All browsing and mutation endpoints return correct data | ❌ |
| AC-24 | No artificial protection on managed components — all operations available; no IsManaged check before unregister/update. Dataverse is the authority on what can be modified. | ❌ |
| AC-25 | RPC `plugins/registerStep` accepts `eventHandlerType` (pluginType or serviceEndpoint) and `eventHandlerId` to support registering steps on service endpoints and webhooks | ❌ |
| AC-26 | RPC `plugins/registerStep` accepts `secureConfiguration` parameter and passes it through to `UpsertStepAsync` | ❌ |
| AC-27 | CLI `ppds plugins register step` accepts `--event-handler-type` flag (pluginType or serviceEndpoint, default: pluginType) to register steps on service endpoints | ❌ |

### Reference Assembly Cache Acceptance Criteria

The embedded net462 ZIP defines the expected cache files and their uncompressed lengths.
Cache validation requires the completion sentinel and every expected file at its expected
length, including non-core facades. Missing or truncated content triggers staged
re-extraction; unrelated files cannot substitute for required assemblies. Valid caches,
including caches from earlier CLI builds with the same ZIP, are reused without rewriting.
Validation rejects ZIP entry paths outside the cache, including similarly prefixed siblings.
On local filesystems with OS file locking enabled, repairs exclusively open a persistent
`<hash>.lock` file beside the replaceable cache and
revalidate after acquiring it, so delayed callers preserve a concurrent winner across
processes and terminal sessions. Lock contention retries for at most 30 seconds; closing
the handle or exiting releases ownership. Failure retains the existing stderr warning
and runtime-reference fallback. External mutation during use (including deletion of an
active lock file) is outside this completeness guarantee.
This checks completeness, not authenticity against malicious same-length replacements.
The user-account trust boundary below prevents other unprivileged accounts from supplying
those files; processes running as the same account and administrators remain trusted.

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-52 | Missing non-core reference assemblies and truncated facades recover even when the sentinel and mscorlib survive or an unrelated file preserves the file count; ZIP validation rejects paths outside the cache | `GetNet462ReferenceAssemblyDirectory_MissingNonCoreAssembly_RestoresExactContent`, `GetNet462ReferenceAssemblyDirectory_TruncatedFacade_RestoresExactContent`, `IsPopulated_EntryOutsideCache_RejectsEvenWhenFileExists` | ✅ |
| AC-53 | A complete cache is reused without replacing files, changing timestamps, or leaving staging directories | `GetNet462ReferenceAssemblyDirectory_ValidCache_PreservesExistingFiles` | ✅ |
| AC-54 | Concurrent initialization and recovery return complete caches, preserve a winner even when another caller has already observed a cache miss, and clean up staging directories | `GetNet462ReferenceAssemblyDirectory_ConcurrentCalls_ReturnCompleteCache`, `GetNet462ReferenceAssemblyDirectory_StaleCacheMiss_PreservesConcurrentWinner` | ✅ |
| AC-55 | A blocked publication returns null through the existing warning/fallback path, cleans staging, and can recover after the obstruction is removed | `GetNet462ReferenceAssemblyDirectory_BlockedPublication_CleansStagingAndCanRetry` | ✅ |

### Reference Assembly Cache Trust Boundary

The reference cache lives under the OS `LocalApplicationData` directory at
`PPDS/cache/net462-ref/<zip-hash>`. Neither the legacy
`<temp>/ppds-<username>/net462-ref` tree nor its contents are read, migrated, repaired,
or deleted. Missing/relative local application data paths fail with the existing stderr
warning and runtime-reference fallback; there is no fallback to a shared cache.

Before a cache is reused or repaired, its storage hierarchy must be protected against
other unprivileged OS accounts. On Unix, ancestors must belong to the effective user or
root and must not be group/other writable (root-owned sticky ancestors such as `/tmp`
are allowed). Cache-owned directories/files must belong to the effective user and must
not be writable by group/other; new directories are created with mode 0700. Staging stays
private during extraction; newly extracted Unix directories/files are normalized to
0700/0600 and validated before publication, including when default ACLs are inherited.
New Unix lock files use 0600. Pre-existing permissions are never repaired. macOS extended
ACLs are also checked: deny entries and read/list/search-only allows are accepted;
mutation-capable allows (including inheritable grants), unknown forms, and ACL inspection
failures are rejected. This conservative policy also rejects custom write grants to
otherwise trusted principals rather than implementing UUID/group membership resolution.
On Windows, cache owners and mutation-capable ACL entries are limited to the current user,
SYSTEM, and local Administrators; OS ancestors additionally permit TrustedInstaller.
Private cache directories are created with a protected DACL. Ancestor checks allow creation
of unrelated siblings, but never removal/replacement of the selected existing directory,
attribute changes, or security-descriptor changes by an untrusted principal. Effective and
inherit-only ACEs are distinguished; pre-existing cache children are checked individually.
AppContainer package/capability allow entries (`S-1-15-2-*`/`S-1-15-3-*`) do not confer
ordinary account access: Windows requires both account and AppContainer checks to pass.
They are ignored only when assessing cross-account mutation, never accepted as owners;
ordinary untrusted user/group mutation grants still reject the path.

System/user-owned ancestor links may resolve only into a separately validated protected
hierarchy; the original traversal is validated before resolution, and subsequent I/O uses
the resolved path. Links/reparse points in cache-owned
directories, cached files, or the lock file are rejected before reading or cleanup.
Unsafe pre-existing permissions/ownership are rejected, not silently changed. The lock,
staging directories, warm reuse, and corrupt-cache repair retain AC-52–55 behavior inside
this boundary. Validate the persistent lock before opening it, then inspect cache trust
and completeness while holding that lock so readers cannot inspect a tree mid-repair.
Failures identify the unsafe path on stderr and preserve stdout for data.

This boundary protects against other unprivileged accounts on local filesystems with
normal OS access control. Same-account attackers, administrators/root, hostile filesystems,
and deliberate post-validation mutation by those trusted actors are non-goals. Cache
hashes identify the embedded resource; they are not signatures over cached contents.
Metadata inspection does not execute reference assemblies. This boundary does not change
resolver ordering, which is specified under single-file extraction verification (#1331).

`reference-cache-trust.yml` runs the focused filesystem tests and the actual default-path
probe on all five shipped native RIDs. `PrivateCache_IgnoresLegacySeed` uses only a marked,
disposable temp fixture for poisoned legacy contents. `CrossUserCacheBoundary` runs in a
disposable Linux container with its existing `nobody`/`www-data` identities; it checks
pre-seeding/squatting, unauthorized writes/deletes/replacement, unsafe ownership, default
ACL inheritance, intermediate links, special files, and concurrent process recovery.
No host identities or account permissions are created or changed by these fixtures.

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-61 | Resolve the cache under protected per-user storage and never consume or delete a pre-seeded legacy temp cache | `DefaultPath_UsesLocalApplicationData`, `PrivateCache_IgnoresLegacySeed` | ✅ |
| AC-62 | Reject unsafe cache ownership/permissions; another unprivileged account cannot create, replace, delete, or modify content in new storage | `Prepare_UnsafePermissions_RejectsWithoutChangingContent`, `CrossUserCacheBoundary` | ✅ |
| AC-63 | Reject cache/lock/file redirection before reading, extraction, or cleanup, preserving link targets | `Prepare_CacheLinks_RejectsWithoutChangingTarget` | ✅ |
| AC-64 | Unavailable or unsafe private storage produces an actionable stderr warning, no stdout, and no shared-temp fallback | `GetReferenceDirectory_UnsafeStorage_WarnsAndPreservesContent` | ✅ |
| AC-65 | Private storage retains complete-cache reuse, missing-file recovery, and concurrent repair across native shipped platforms | `PrivateCache_RecoveryAndReuse`, `PrivateCache_WaitsForRepairLockBeforeTrustInspection`, `GetNet462ReferenceAssemblyDirectory_ConcurrentCalls_ReturnCompleteCache` | ✅ |

### NuGet Plugin Package Acceptance Criteria

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-28 | First-time NuGet package registration sends the verified publisher-prefixed literal root `.nuspec` ID, version, package content and solution association | `UpsertPackageAsync_CreatesPackageWithNuspecVersion_WhenNotExists` | ✅ |
| AC-29 | Re-deploying an existing NuGet package updates content without attempting to change immutable name or version | `UpsertPackageAsync_UpdatesContentOnly_WhenPackageExists` | ✅ |
| AC-30 | Missing or inconsistent root `.nuspec` metadata fails with a structured validation error before any Dataverse write | `UpsertPackageAsync_RejectsPackageWithoutVersion`, `UpsertPackageAsync_RejectsMismatchedPackageName` | ✅ |
| AC-31 | A package with no supported framework group (e.g. only `lib/netstandard2.0`) fails locally with a structured error naming Dataverse's supported `lib/net462`, `lib/net471`, and `lib/net48` groups | `Extract_UnsupportedFrameworkPackage_ThrowsStructuredValidationError`, `UpsertPackageAsync_RejectsUnsupportedPackageFrameworkBeforeDataverseCall` | ✅ |
| AC-32 | Plugin extraction accepts the Dataverse-supported `lib/net471` and `lib/net48` asset groups | `Extract_Net471Package_SelectsSupportedPluginAssembly`, `Extract_Net48Package_SelectsSupportedPluginAssembly` | ✅ |
| AC-35 | A zero-attribute runtime `IPlugin` package uses the assembly manifest simple name, includes runtime plug-in types in `allTypeNames`, and does not invent registration steps | `Extract_ZeroAttributeRuntimePlugin_UsesManifestNameAndDoesNotInventSteps` | ✅ |
| AC-36 | Package inspection selects the only plausible primary assembly and rejects multiple plausible primaries with their candidate names | `Extract_RuntimePluginAndDependency_SelectsOnlyPluginAssembly`, `Extract_MultiplePlausiblePluginAssemblies_RejectsWithCandidateNames` | ✅ |
| AC-37 | Dry-run and real deployment reject a configured/manifest assembly-name mismatch before any package lookup or `UpsertPackageAsync` call | `DeployAssemblyAsync_MismatchedPackageAssembly_FailsBeforeAnyUpload` | ✅ |
| AC-38 | Configured package assembly names and Dataverse assembly lookup are case-insensitive | `DeployAssemblyAsync_PackageAssemblyNameComparison_IsCaseInsensitive`, `GetAssemblyIdForPackageAsync_MatchesAssemblyNameCaseInsensitively` | ✅ |
| AC-39 | An assembly that is unexpectedly unavailable after upload returns structured read-only inspection/retry guidance, identifies unregister as destructive, and performs no automatic cleanup | `DeployAssemblyAsync_AssemblyUnavailableAfterUpload_ReturnsStructuredRecoveryWithoutCleanup` | ✅ |
| AC-40 | Runtime plug-in discovery follows resolvable external base classes (including constructed generic bases) and derived interfaces, explores all inheritance branches before surfacing an unresolved dependency, keeps unrelated unresolved interface lineages isolated, excludes annotated and unannotated open generic implementations, and returns actionable `--reference-dir` guidance when an unresolved lineage prevents finding any candidate | `Extract_RuntimePluginInheritedThroughExternalBase_DetectsConcreteType`, `Inspect_RuntimePluginInheritedThroughExternalGenericBase_DetectsConcreteType`, `Extract_RuntimePluginThroughExternalDerivedInterface_DetectsConcreteType`, `Inspect_RuntimePluginWithUnresolvedUnrelatedSdkInterface_KeepsPluginCandidate`, `Inspect_RuntimePluginWithUnresolvedInterfaceBeforeResolvableBase_KeepsPluginCandidate`, `Extract_OpenGenericRuntimePlugin_RejectsPackageWithoutDeployableCandidate`, `Extract_AnnotatedOpenGenericRuntimePlugin_RejectsPackageWithoutDeployableCandidate`, `Extract_UnresolvedExternalBase_ExplainsReferenceDirRecovery`, `Extract_UnresolvedExternalGenericBase_ExplainsReferenceDirRecovery` | ✅ |
| AC-41 | A configuration extracted with `--reference-dir` remains deployable after that machine-local dependency path is unavailable; deploy preflight uses package identity and still performs no upload during dry-run | `DeployAssemblyAsync_ConfigExtractedWithReferenceDir_DryRunDoesNotReloadDependencyGraph` | ✅ |
| AC-42 | Runtime plug-in matching requires a direct reference to `Microsoft.Xrm.Sdk`, version 9.0.0.0, neutral culture, and its official public-key token; local type definitions, wrong-name/token/version/culture lookalikes, and type-forwarded non-SDK identities fail closed | `Extract_ZeroAttributeRuntimePlugin_UsesManifestNameAndDoesNotInventSteps`, `Extract_SpoofedPluginInterfaceFromUnrelatedAssembly_RejectsPackage`, `Extract_LocalTypeDefinitionNamedIPlugin_RejectsPackage`, `Extract_IPluginFromMicrosoftXrmSdkWithWrongToken_RejectsPackage`, `Extract_IPluginFromMicrosoftXrmSdkWithInvalidVersionOrCulture_RejectsPackage`, `DeployAssemblyAsync_InvalidSdkVersionOrCulture_FailsBeforeServerCalls`, `Extract_IPluginForwardedFromNonSdkIdentity_RejectsPackage` | ✅ |
| AC-43 | Deploy manifest preflight inspects the buffered package snapshot that is subsequently uploaded rather than reopening a mutable path; replacing the path after buffering cannot let mismatched bytes reach `UpsertPackageAsync` | `InspectConfiguredAssemblyIdentity_UsesBufferedPackageSnapshot`, `DeployAssemblyAsync_PathReplacedAfterBuffering_RejectsBufferedMismatchBeforeUpload` | ✅ |
| AC-44 | A rebuilt package that retains configured types but adds another portable plausible primary fails as ambiguous before dry-run package lookup or real upload | `DeployAssemblyAsync_RebuiltPackageAddsPlausibleAssembly_FailsBeforeLookupOrUpload` | ✅ |
| AC-45 | Custom APIs nested under an assembly are deployed only when that assembly succeeds, so a failed package preflight cannot bind them to a stale Dataverse plug-in type | `SelectAssemblyCustomApisForDeployment_GatesApisOnAssemblySuccess`, `SelectAssemblyCustomApisForDeployment_FailedPackagePreflightSkipsAssemblyApis` | ✅ |
| AC-46 | Deploy performs one whole-configuration local preflight before profile/auth/environment resolution or any Dataverse call, rejects repeated canonical paths and duplicate root package IDs, and retains the exact bytes for later deployment so one invalid assembly cannot permit later assembly or root-API mutation | `ExecuteAsync_FirstPreflightFailure_DoesNotCreateProfileOrMutateLaterConfiguration`, `PreflightAssembliesAsync_RejectsDuplicateCanonicalPath`, `PreflightAssembliesAsync_RejectsDuplicatePackageIdAcrossPaths`, `ExecuteAsync_PathReplacedAfterGlobalPreflight_UploadsRetainedSnapshot` | ✅ |
| AC-47 | Buffered package-wide ambiguity detection follows package-local `TypeReference` and constructed-generic `TypeSpecification` inheritance with cycle protection; full external AssemblyRef identity must match, only .NET Framework libraries identified by the framework's own strong-name key, and a base class from the official `Microsoft.Xrm.Sdk`, are treated as terminal, and unresolved/malformed added candidates (including custom `System.*` dependencies) fail closed during extraction and before dry-run lookup or upload | `DeployAssemblyAsync_RebuiltPackageAddsInheritedPlugin_FailsBeforeServerCalls`, `DeployAssemblyAsync_AddedInheritanceWithWrongTokenDependency_FailsClosedBeforeServerCalls`, `DeployAssemblyAsync_AddedUnresolvedCandidateAncestry_FailsBeforeServerCalls`, `Extract_WrongTokenSameNameInheritanceDependency_DoesNotProvePlugin`, `Extract_MixedPackageWithUnresolvedCandidateAncestry_FailsClosed` | ✅ |
| AC-48 | `PluginStep`/`CustomApi` primary evidence and subordinate `PluginImage`/`CustomApiParameter` metadata are bound to the official strong-named `PPDS.Plugins` identity (name, neutral culture, public-key token; version unpinned); local, wrong-token, and forwarded lookalikes do not qualify or serialize, and every official annotated handler is validated before deployability filtering as a public, concrete, closed runtime `IPlugin` | `Extract_LookalikeRegistrationAttribute_DoesNotQualifyAssembly`, `Extract_SameNameWrongTokenPpdsAttribute_DoesNotQualifyAssembly`, `Extract_LocalLookalikeSubordinateAttribute_IsNotSerialized`, `Extract_WrongTokenSubordinateAttribute_IsNotSerialized`, `Extract_ForwardedSubordinateAttribute_IsNotSerialized`, `DeployAssemblyAsync_SpoofedRegistrationMetadata_FailsBeforeServerCalls`, `Extract_OfficialRegistrationOnNonPluginHandler_RejectsPackage`, `Extract_MixedValidPluginAndInvalidOfficialHandler_RejectsPackage`, `DeployAssemblyAsync_OfficialRegistrationOnNonPluginHandler_FailsBeforeServerCalls`, `DeployAssemblyAsync_MixedInvalidOfficialHandler_FailsBeforeServerCallsEvenWithMatchingDigest` | ✅ |
| AC-49 | Extraction validates containment and reads metadata from one immutable package snapshot and records its SHA-256; deploy accepts an unchanged package whose external ancestry was proven with `--reference-dir`, but the digest can waive only unresolved ancestry and never missing/non-deployable types, stripped evidence, invalid annotations, or malformed metadata | `Inspect_BufferedSnapshotDoesNotReopenReplacedPackagePath`, `DeployAssemblyAsync_StrippedPluginEvidence_FailsBeforeServerCalls`, `DeployAssemblyAsync_MixedInvalidOfficialHandler_FailsBeforeServerCallsEvenWithMatchingDigest`, `DeployAssemblyAsync_ConfigExtractedWithReferenceDir_DryRunDoesNotReloadDependencyGraph` | ✅ |
| AC-50 | Cancellation propagates immediately from local preflight or deployment and cannot be converted into a failed result followed by profile creation, a later assembly/API mutation, or post-step image work | `ExecuteAsync_CancellationDuringPreflight_DoesNotCreateProfileOrContinue`, `ExecuteAsync_CancellationAfterFirstAssembly_DoesNotTouchLaterAssemblyOrApis`, `DeployAssemblyAsync_CancellationDuringUpload_RethrowsAndStopsDeployment`, `DeployAssemblyAsync_CancellationAfterStep_DoesNotInspectOrUpsertImages` | ✅ |
| AC-51 | Extraction and deploy tie evidence to each configured runtime, step-owner, and Custom API handler TypeDef and verify it remains a public, concrete, closed class, an exact runtime `IPlugin`, and instantiable through a public `()`, `(string)`, or `(string, string)` constructor; removing, renaming, privatizing, abstracting, opening, stripping, or changing one handler to an unsupported constructor fails before profile creation, dry-run lookup, or real upload even when another valid plug-in remains | `Extract_RuntimePluginWithSupportedDataverseConstructor_Succeeds`, `Extract_RuntimePluginWithoutSupportedDataverseConstructor_RejectsPackage`, `DeployAssemblyAsync_RebuiltPackageRemovesConfiguredType_FailsBeforeLookupOrUpload`, `DeployAssemblyAsync_ConfiguredTypeLosesRuntimeDeployability_FailsBeforeServerCalls`, `ExecuteAsync_UnsupportedPluginConstructor_FailsBeforeProfileCreation` | ✅ |
| AC-60 | Packages targeting only netstandard2.0 or net8.0 fail locally; their diagnostic requires a supported .NET Framework target and strong-name signing for loose assemblies and does not offer repackaging alone as a workaround | `Extract_UnsupportedModernFramework_ExplainsLooseAssemblyRequirements`, `UpsertPackageAsync_UnsupportedModernFramework_ExplainsRequirementsBeforeConnecting` | ✅ |
| AC-143 | A package that includes an assembly of early-bound classes and no `Microsoft.Xrm.Sdk` extracts without `--reference-dir`, and a rebuild of it passes the local deploy checks; an unresolved SDK interface or a base class from an unknown assembly is still refused (#2290) | `Extract_PackageWithEarlyBoundAssembly_NeedsNoReferenceDir`, `InspectConfiguredAssemblyIdentity_RebuiltPackageWithEarlyBoundAssembly_IsAccepted`, `Extract_UnresolvedSdkInterface_IsNotTreatedAsKnown`, `OfficialSdk_HasNoClassThatImplementsIPlugin`, `Extract_MixedPackageWithUnresolvedCandidateAncestry_FailsClosed` | ✅ |

### Edge Cases

| Scenario | Input | Expected Output |
|----------|-------|-----------------|
| No plug-in assembly in package | Loadable DLLs with no concrete `IPlugin` or PPDS registration metadata | Structured local error with inspection and discovery counts |
| Zero-attribute runtime plug-in | One concrete `IPlugin`, no PPDS attributes | Manifest assembly name and runtime type in `allTypeNames`; empty `types` array |
| Ambiguous package | Two plausible primary plug-in assemblies | Structured local error listing both candidate names |
| Stale configured assembly name | Config name differs from package manifest | Failure before dry-run lookup or package upload |
| External runtime base/interface | Concrete plug-in inherits `IPlugin` through a resolvable assembly reference, including a constructed generic base | Concrete type included in `allTypeNames`; unresolved reference names `--reference-dir` recovery |
| Unrelated unresolved interface | A valid plug-in assembly exports a helper implementing an unavailable non-`IPlugin` interface, or one concrete plug-in reaches such an interface before a resolvable `IPlugin` base | All inheritance branches are explored and proven runtime plug-ins remain candidates; the unrelated lineage does not abort assembly inspection |
| Open generic plug-in | Public non-abstract `Plugin<T> : IPlugin`, with or without registration attributes | Excluded from runtime and annotation candidates because Dataverse cannot instantiate the open type |
| Spoofed plug-in interface | A local type, wrong-name/wrong-token assembly, or type-forwarded non-SDK identity exposes `Microsoft.Xrm.Sdk.IPlugin` | Fails closed; not treated as a Dataverse runtime plug-in candidate |
| Spoofed PPDS registration | Local, wrong-token, or forwarded types use the `PPDS.Plugins.PluginStepAttribute`/`CustomApiAttribute` full names | Fails closed; only the official strong-named PPDS assembly qualifies |
| Official annotation on non-plug-in | Concrete type has an official `PluginStep` or `CustomApi` attribute but is not a runtime `IPlugin` | Local validation error before profile/auth, lookup, upload, or API mutation |
| Duplicate deployment source | Two configuration entries resolve to the same path, or different paths have the same root package ID | Whole configuration fails before profile/auth or Dataverse calls |
| Multiple steps on one class | Class with 3 attributes | 3 step entries in config |
| Image without StepId | Single-step class | Image associated with that step |
| Image with mismatched StepId | StepId not matching any step | Image ignored (warning logged) |

### Test Examples

```csharp
[Fact]
public async Task Extract_AssemblyWithPluginStep_ReturnsValidConfig()
{
    // Arrange
    var extractor = AssemblyExtractor.Create("TestPlugin.dll");

    // Act
    var config = extractor.Extract();

    // Assert
    config.Assemblies.Should().HaveCount(1);
    config.Assemblies[0].Types.Should().NotBeEmpty();
}

[Fact]
public async Task Deploy_IdempotentOnSecondRun()
{
    // Arrange
    var service = new PluginRegistrationService(pool, logger);

    // Act
    var id1 = await service.UpsertAssemblyAsync("Test", bytes, null);
    var id2 = await service.UpsertAssemblyAsync("Test", bytes, null);

    // Assert
    id1.Should().Be(id2); // Same GUID
}
```

---

## Related Specs

- [architecture.md](./architecture.md) - Application Services pattern used by PluginRegistrationService
- [connection-pooling.md](./connection-pooling.md) - Connection pool used for Dataverse access
- [cli.md](./cli.md) - CLI command structure
- [plugin-traces.md](./plugin-traces.md) - Plugin trace log inspection and management
- [service-endpoints.md](./service-endpoints.md) - Service endpoints and webhooks (extends shared Plugins panel)
- [custom-apis.md](./custom-apis.md) - Custom API registration (extends shared Plugins panel)
- [data-providers.md](./data-providers.md) - Virtual entity data providers (extends shared Plugins panel)

---

## Roadmap

- Workflow assembly support (custom workflow activities)
- Plugin dependency graph visualization
- Assembly signature validation before deployment
- Plugin profiler integration (install/uninstall, start/stop per-step profiling)

---

## Changelog

| Date | Change |
|------|--------|
| 2026-12-22 | Plugins panel: suggestions for messages and tables, and a column list; AC-14 |
| 2026-12-22 | Registering a step or image never changes an existing one; field resets and image type moved to `update`; AC-144 (#2267) |
| 2026-12-22 | Extension Surface rewritten for the Plugins panel as built: strict messages, step and image editing, target checks on every write; custom API and data provider forms removed (#2044, #2164, #2274, #2275, #2276) |
| 2026-12-04 | Assembly, plugin type and (MCP) package names matching more than one record are refused instead of resolved to the first match; assemblies are selected by name only; `register type` and `register step` take an id; AC-142 (#2018) |
| 2026-11-17 | Incomplete comparison now exits 12 (`ExitCodes.Incomplete`) instead of 2, for `plugins diff` and 2.0 `plugins deploy` verification; 2 is reserved for failures. Updated AC-82, AC-93, AC-138, AC-139 and the `plugins diff` command section |
| 2026-10-29 | Protected per-user reference-cache storage, OS permission/link validation, untouched legacy storage, and native/cross-user trust-boundary AC-61–65 (#1329) |
| 2026-10-29 | Reference cache completeness, preservation, concurrent recovery, and failure-path ACs (#1358) |
| 2026-03-26 | v1 completion: remove IsManaged gatekeeping (#660), secureConfiguration in RPC (#63), service endpoint step support (#65) |
| 2026-03-23 | Added Extension, MCP, RPC surfaces; new annotation properties; CLI enable/disable; updated ACs |
| 2026-03-18 | Merged TUI surface content from tui-plugin-registration.md per SL3 |


## Versioned reconciliation compatibility contract

Registration files opt into full nonsecret reconciliation only with version "2.0".
Missing version and "1.0" retain legacy deployment optional omission/null/empty
preservation; unsupported versions are rejected before authentication or mutation.
Ordinary model deserialization does not select deployment intent. Command/service
entry points apply the validated root contract explicitly. Generic input model
round trips preserve legacy values; extract/output serialization separately excludes
secure configuration. Secure omission/null preserves existing state; secret equality
is never inferred. Ordinary version 2 deployment reconciles declared supported
nonsecret fields without independent pruning. Explicit version 2 `--clean` and
standalone `plugins clean` use the image-only cleanup contract below; no parent
registration deletion is authorized by that contract.

Established Update operations retain non-null empty description/filtering attributes
and image attributes as clears; null/absence preserves. Register/upsert legacy empty
placeholders have a separate contract. Original public update-record constructors and
Deconstruct arities remain available; old service implementations do not gain a new
abstract member obligation. Existing positional RPC environment/profile slots remain.

Version 2 uses explicit PPDS defaults: CallingUser, empty ordinary text/filtering,
false async auto-delete where applicable, canBeBypassed=true and read-only=false;
images default to all attributes, alias=name and message-specific property. Preview
and diff expose the same normalized desired state. Extracted v2 source defaults are
authoritative and do not silently inherit old optional overrides/reset lists. Version
1 extraction retains its established deployment overlay behavior. Neither version
claims secret equality, whole-environment equality, ownership receipts or rollback.

| ID | Criterion | Test | Status |
|----|-----------|------|--------|
| AC-87 | Missing/1.0 file versions retain legacy optional preservation; only 2.0 selects full nonsecret reconciliation and unsupported versions fail before connection/writes. | `LegacyVersions_PreserveOmittedNullAndEmptyOptionalFields`, `InvalidVersionOrStructure_FailsWithSafeCodedError`, `UnsupportedVersion_DeployRejectsBeforeConnectionOrArtifactAccess` | ✅ |
| AC-88 | Established Update empty-string clears remain writes while null/absence preserves; register placeholders remain separate. | `Compatibility_UpdateStep_EmptyDescriptionWritesExactEmpty`, `Compatibility_UpdateStep_EmptyFilteringAttributesWritesExactEmpty`, `Compatibility_UpdateImage_EmptyAttributesWritesExactEmpty`, `Compatibility_UpdateStep_NullOrOmittedOptionalFieldsPreserve`, `Compatibility_UpdateImage_NullOrOmittedAttributesPreserve`, `EmptyUpdateClears_StaySeparateFromRegisterPlaceholders` | ✅ |
| AC-89 | Generic model deserialize/serialize does not silently select Deploy intent or discard input secrets; explicit extract/output serialization redacts secrets and preserves versioned presence. | `GenericModelRoundTrip_RetainsSecretAndPatchIntent_ExplicitOutputRedacts`, `GenericStepJsonRoundTrip_PreservesPatchIntentAndSuppliedValues`, `GenericImageJsonRoundTrip_PreservesPatchIntentAndSuppliedValues`, `GenericStepJsonRoundTrip_DoesNotDiscardSuppliedSecureInput` | ✅ |
| AC-90 | Original public update-record constructor/Deconstruct signatures and old interface implementors remain usable; positional RPC target/profile slots and register synchronous-default behavior remain compatible. | `StepUpdateRequest_OriginalEightParameterConstructorRemainsCallable`, `StepUpdateRequest_OriginalEightParameterDeconstructRemainsCallable`, `ImageUpdateRequest_OriginalTwoParameterConstructorRemainsCallable`, `ImageUpdateRequest_OriginalTwoParameterDeconstructRemainsCallable`, `NewResolver_DoesNotAddAnAbstractObligationToExistingImplementors`, `RpcLegacyPositionalArray_PreservesExplicitTargetAndProfile`, `RpcRegisterStep_EmptyLegacyModeCreatesWithSynchronousDefault` | ✅ |
| AC-91 | Version 2 normalizes every applicable declared nonsecret field/default consistently across preview, write and diff; v1 does not adopt these omission resets. Real v2 deployment reads back stored nonsecret state and reports drift/incomplete as non-success; dry-run remains preview-only. | `VersionTwo_OmissionAndNullReconcileDeclaredDefaults`, `VersionTwoOmission_WritesNonsecretDefaultsWithoutTouchingSecureConfiguration`, `Version2_PostApplyReadControlsEnvelopeAndExitCode`, `Version2_DryRunIsPreviewOnlyWithoutWritesOrPostApplyVerification`, `Version1_DoesNotAddPostApplyVerification`, `Plan_ExposesBroadDefaultsWithoutOrdinaryOrSecureValues` | ✅ |
| AC-92 | Version 2 extraction uses fresh source/default intent without sticky legacy overrides; v1 retains its established overlay behavior. | `ExtractionVersion_ControlsLegacyOverlayAndResetInheritance`, `ExtractionExplicitVersion_CanOptIntoFreshDefaultsWithoutRewritingInput`, `UnsupportedExistingVersion_CannotBeBypassedWithExtractionOverride`, `ExtractionUpgrade_RejectsUnknownEvenInUnmatchedSourceBeforeMerge` | ✅ |
| AC-93 | Machine-readable comparison keeps existing data[] shape, reports truthful complete/drift/incomplete status and never presents unknown coverage as verified equality. | `ActualDiff_RetainsArrayAndReportsTruthfulSuccessStatusAndExit` (unknown property: exit 12, success=false, incomplete), `RealCommand_IncludeHidden_ReversesReadExclusion`, `RealCommand_JsonAndExitCode_ReportTruthfulStatus`, `RealCommand_TextMatch_DoesNotClaimWholeEnvironmentEquality`, `DeployReconciliationVerificationTests.Version2_PostApplyReadControlsEnvelopeAndExitCode` (incomplete verification exits 12), `Version2_FailedDeploy_StillExitsFailureNotIncomplete` | ✅ |
| AC-94 | Secret input/output/equality boundaries remain explicit, unknown fields/capabilities fail closed for requested reconciliation, and messages contain no configuration secrets. | `Version2_UnknownFieldsRejectBeforeConnectionOrDefaultClears`, `DirectReconcileUnknownFields_RejectsBeforeClientCheckout`, `UnknownFields_VersionTwoRejectsAllScopesWithoutStamping_LegacyPreserves`, `SecureConfiguration_SuppliedOrOmitted_IsExcludedWithoutMakingComparisonIncomplete`, `UnavailableManagedField_IsIncompleteRatherThanEqualDefault`, `RealCommand_UnsecureChange_RedactsAllOutput` | ✅ |
| AC-95 | Ordinary reconciliation never independently prunes images; v2 cleanup requires explicit image-list authority and never expands parent deletion. Missing authority is rejected before connection; parent orphans remain visible drift. | `Version2_ExtraStoredImageIsDriftWithoutIndependentDeletion`, `Version2_CleanOmittedImagesIsRejectedBeforeConnectingOrMutating`, `OrphanStepWarning_UsesCleanupGuidanceForTheSelectedFileVersion`, `ExtraImages_AreDriftWithoutIndependentDeletion` | ✅ |
| AC-96 | Failures/cancellation preserve acknowledged/unknown nonsecret outcomes without implying ownership, persisted convergence, rollback or successful cleanup. | `FailedFollowOn_RetainsAcknowledgedRowAndUnknownPhase`, `SecureWriteThenRowFailure_RetainsSecureAcknowledgementWithoutPlaintextOrFalseRowCount`, `StateCancellation_PreservesOriginalExceptionAndAcknowledgedRow`, `DeployFollowOnFailure_CountsAcknowledgedRow_AndCancellationRetainsPreviousAssembly`, `Plan_CancellationStopsBeforeReadingFieldValues` | ✅ |

### Explicit version 2 image cleanup

Persisted release acceptance remains incomplete: report #1519 criteria 5–6 require each nonsecret value/default reset to survive actual deploy and a no-drift readback, and #1520 criterion 7 requires the same actual deploy/diff agreement. The original #1314 bounded live roundtrip is also unproven. Passing mock state transitions, command factories or polling-helper tests cannot substitute for those observations. Secure omission preserves the existing value/link and never establishes secret equality; v1 legacy cleanup and v2 image-only cleanup remain distinct. No image-cleanup path grants parent deletion or atomicity.

| File contract / invocation | Authority |
|---|---|
| Missing version or 1.0, ordinary deploy | Legacy writes; no independent image pruning |
| Version 1.0, deploy --clean | Existing legacy orphan-step cleanup |
| Version 1.0, plugins clean | Existing legacy orphan-step and empty-type cleanup |
| Version 2.0, ordinary deploy | Nonsecret reconciliation; no independent deletion |
| Version 2.0, deploy --clean / plugins clean | Same image-only planner on configured, uniquely owned steps; all parent registrations retained |

Version 2 cleanup requires an explicitly supplied complete `images` list on every
configured step. `images: []` authorizes clearing that step's owned images; omission
or a duplicated `images` key (in any casing) cannot silently become clear authority; property names bind case-insensitively, so a single `"Images": []` is an explicit empty list.
Generic model JSON preserves this distinction and input secrets; explicit output
still redacts secrets. Nonempty imperative image lists remain serializable.

The complete plan for every configured scope precedes mutation. Package authority
requires validated local nupkg identity, an exact selected package ID and a matching
assembly parent. Names, filters and solution membership alone do not establish
ownership. Scoped list inventories select unique candidates; by-ID reads verify
the assembly/type/functional-step/image chain. Hidden, managed, noncustomizable,
unavailable or ambiguous targets fail visibly rather than disappearing from a plan.
Unconfigured parent counts and observed scoped counts remain visible.

Deploy buffers its artifacts and completes all ordinary supported writes before
applying the frozen whole plan; standalone clean plans all assemblies before any
delete. Dry-run reports exact IDs without writes. Only planned image IDs can be
deleted, after ownership is rechecked; new/unplanned images remain. Current
DeleteImageAsync exposes no conditional-rowversion/transaction contract, so a
change after the final read remains possible. Acknowledged and dispatched-unknown
effects are retained; cancellation/failure stops later calls and never implies
rollback or whole-environment equality. Post-deploy diff keeps its existing scoped
nonsecret coverage and non-success for remaining drift/incomplete reads.

The 339-case focused offline mock/command/SDK-boundary suite passed with no skipped case; the composed full ordinary unit-test matrix passed as well. The ✅ rows below describe those client contracts. They do not establish live Dataverse deploy-to-diff convergence, admission of a fixture artifact, or exhaustive server constraints.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-97 | Explicit empty/list authority prunes only unlisted images on configured steps; omitted/duplicate image-list authority is refused. | `ExplicitEmptyImages_DeletesOnlyImagesOnConfiguredStep`; `ExplicitKeepList_RetainsNamedImageAndDeletesOnlyExtraId`; `OmittedImages_RejectsBeforeAnyMutation`; `DuplicateImageLists_AreRejectedInsteadOfSelectingDeleteAuthority` | ✅ |
| AC-98 | Generic step/config and explicit output preserve omitted versus empty authority without changing the public List API or discarding generic secure input. | `JsonRoundTrip_PreservesEmptyVersusOmittedImageAuthority`; `GenericJson_NonemptyImperativeImageListAndInputSecretRemain` | ✅ |
| AC-99 | v1 cleanup remains legacy-compatible and v2 never deletes parent registrations, including empty configured-type scopes. | `Version1_CleanupRetainsLegacyParentDeletionWithoutIndependentImagePruning`; `EmptyConfiguredTypes_NeverDeletesUnconfiguredParents` | ✅ |
| AC-100 | All requested scopes are validated/planned before the first write; duplicates, incomplete identity/ownership and later inventory failures stop cleanup. | `AmbiguousInventory_RejectsWholePlanBeforeMutations`; `UnavailableOrForeignOwnership_RejectsBeforeMutations`; `LaterStepInventoryFailure_DoesNotPartiallyDeleteEarlierImages`; `Authority_IsValidatedAcrossAllAssembliesBeforeReading`; `LaterAssemblyAmbiguity_CannotPartiallyApplyAnEarlierPlan` | ✅ |
| AC-101 | Rechecks refuse changed assembly/package/type/step/image ownership, identity or protection before deletion; unplanned images remain and counts are visible. | `ChangedOwnershipOrIdentity_RejectsBeforeAnyDelete`; `NewUnplannedImage_RemainsAndIsVisibleInCounts` | ✅ |
| AC-102 | Preview reports exact image/parent IDs; actual deletion dispatches only the planned image logical name/ID/token through the existing guard and a returned lease. | `DryRun_ReportsExactImageAndParentIdsWithoutMutations`; `ActualRegistrationDelete_DispatchesOneImageIdWithGuardTokenAndReturnedLease` | ✅ |
| AC-103 | SDK failures and cancellation retain acknowledged/unknown effects, original cancellation token and safe public diagnostics, stopping later dispatches. | `DeleteFailure_RetainsAcknowledgementAndUnknownDispatchWithoutDiagnostics`; `CancellationAfterAcknowledgement_StopsBeforeAnotherDispatch`; `RawInventoryFailure_IsCodedAndKeepsPrivateDiagnosticsOutOfTheMessage`; `PluginImagePruningSdkSafetyTests.RawSdkFailure_RetainsRecoveryClassification` | ✅ |
| AC-104 | Both actual CLI handlers use the shared v2 image-only service and truthful JSON/status; deploy planning precedes writes, cleanup follows ordinary writes, then scoped verification runs. | `ActualCleanCommand_UsesTheSharedImageOnlyPlanAndJson`; `Version2_CleanPlansBeforeWritesAndPrunesOnlyImages` | ✅ |

Actual parent by-ID reads require a returned bool `ismanaged`; assembly reads also request a typed `BooleanManagedProperty` `ishidden`. Missing/null/wrong-type protection fields now produce a fixed coded protection-metadata error, including read-only Get callers. Public bool/signature contracts remain unchanged. Hidden assembly state is internal and v2 image-only planning/rechecks refuse it; `IncludeHidden:true` inventories include hidden rows while the default filter remains.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-105 | Actual parent readers reject incomplete protection values; fresh missing/null managed-state rechecks stop all deletes while known bools survive. | `PluginImagePruningSdkSafetyTests.MalformedManagedMetadata_NeverBecomesUnmanaged`; `KnownManagedBoolean_IsPreserved`; `MissingManagedStateAtRecheck_StopsBeforeAnyDelete` | ✅ |
| AC-106 | Actual assembly reader requests typed hidden metadata and rejects unknown state; hidden inventory/parents cannot become empty-success cleanup, with default filters preserved. | `MalformedAssemblyHiddenMetadata_FailsClosed`; `AssemblyReader_RequestsHiddenManagedProperty`; `AssemblyInventory_HonorsIncludeHiddenWithoutChangingDefault`; `HiddenAssembly_CannotBecomeAnEmptySuccessfulPlan`; `HiddenAssemblyRecheck_StopsBeforeAnyImageDelete` | ✅ |
| AC-107 | Parent SDK faults/cancellation keep original identity/token and every strict mock query uses its exact scope with one request per returned lease. | `ReaderSdkFaultAndCancellation_PreserveOriginalCauseAndToken`; `ParentSdkQuery_UsesExactDeclaredScope` | ✅ |

Step/image by-ID readers retain their public bool values and SDK type decoding. Their
existing mandatory-field availability sets now mark present-null attributes unavailable,
as well as absent attributes. V2 image-only planning and fresh pre-dispatch rechecks
refuse that unknown protection state; this does not provide an atomic conditional delete.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-108 | Actual step/image readers distinguish missing/null protection from known typed values; initial planning and first/final fresh rechecks refuse unknown protection before any delete dispatch, preserving exact ID/token/lease checks and existing public bool signatures. | `ActualReader_TracksProtectionAvailabilityAndTypedValue`; `Plan_RejectsUnavailableActualProtectionBeforeAnyDelete`; `Apply_RejectsNewNullProtectionAtActualFreshRead`; `ParentSdkQuery_UsesExactDeclaredScope` | ✅ |
| AC-114 | Operation-specific field writes preserve readable equal create-only values, refuse changed/reset or unknown values before affected writes, and preflight later assemblies before earlier package effects. Progress and typed error/cancellation contracts remain intact. | `PluginStepFieldCapabilityTests`; `PluginStepCapabilityPlanningTests`, including `Reconcile_ImplicitResetOfTrueCreateOnlyField_RefusesBeforeSecureOrStepWrites`, `Reconcile_UnknownUpdateCapabilityEvenWhenEqual_DoesNotClaimSupportedNoOp`, and `Command_LaterAssemblyCapabilityRefusal_PreventsEarlierPackageWrites` | Passed offline (net10.0); original persisted acceptance remains open |

### Conditional direct image updates

Direct image updates use a fresh SDK row version and the seven-field registration
context (parent step, name, image type, alias, message property, attributes and
description). They overlay only the normalized requested edits onto that snapshot
and dispatch one `UpdateRequest` with `IfRowVersionMatches`. This envelope is based
on observed Dataverse compatibility, not a claim that every field is required by
the server. Resending unchanged context can have server audit or business effects.
The conditional request prevents overwriting a row changed after the snapshot; it
does not make a whole deployment atomic. Deploy/upsert behavior is unchanged.

Metadata must establish optimistic concurrency and read/update capability for all
seven fields. A missing genuine `Entity.RowVersion`, malformed context, unavailable
capability or concurrent edit fails clearly. PPDS does not fabricate a token,
refresh and retry, fall back to an unconditional update, or recreate the image.
The mutation lease disables SDK transient retries; other leases keep pool policy.
Failure reporting distinguishes preparation (no dispatch), a rejected or unverified
dispatch, and an acknowledged update whose connection cleanup fails. Cleanup must
not replace the original mutation failure or cancellation token.
Managed/customization enforcement remains with Dataverse. An empty patch remains
a no-op after the existing existence check; explicit empty strings and resets keep
their existing meaning, while omitted values retain the fresh snapshot value.

| ID | Criterion | Test | Status |
|---|---|---|---|
| AC-129 | Direct updates preserve all omitted context, null/empty values and parent identity while applying normalized explicit edits in one conditional request. | `PluginImageConditionalUpdateTests` | Passed offline (net10.0); corrected public path live acceptance pending |
| AC-130 | Unknown/unsupported capability or incomplete SDK snapshot refuses before mutation; stale version and other dispatch failures never retry or fall back. | `PluginImageConditionalUpdateTests` | Passed offline (net10.0) |
| AC-131 | Empty patches, validation, managed delegation, cancellation and separate lease lifetimes remain intact. | `PluginImageConditionalUpdateTests`; `PluginRegistrationServiceGuardTests`; existing image compatibility tests | Passed offline (net10.0) |
| AC-132 | The image-update RPC preserves service error codes and safe outcome messages, including uncertain outcomes and acknowledged-write cleanup failures, without disclosing private diagnostics or changing cancellation and unexpected-error redaction. | `RpcUpdateImage_WirePreservesSafeOutcomeWithoutPrivateDiagnostics`; `RpcUpdateImage_UnexpectedWireFailureRemainsRedacted`; `RpcUpdateImage_CancellationPreservesOriginalToken` | Passed offline (net10.0) |
