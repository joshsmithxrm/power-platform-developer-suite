using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Services.Plugins;

namespace PPDS.Cli.Plugins.Registration;

/// <summary>
/// Options for filtering plugin list results.
/// </summary>
/// <param name="IncludeHidden">Include hidden steps (default: false, hidden steps are excluded).</param>
/// <param name="IncludeMicrosoft">Include Microsoft.* assemblies (default: false, Microsoft assemblies are excluded except Microsoft.Crm.ServiceBus).</param>
public record PluginListOptions(
    bool IncludeHidden = false,
    bool IncludeMicrosoft = false
);

/// <summary>
/// Service for managing plugin registrations in Dataverse.
/// </summary>
/// <remarks>
/// <para>
/// This service provides operations for querying, creating, updating, and deleting
/// plugin assemblies, packages, types, steps, and images in Dataverse.
/// </para>
/// </remarks>
public interface IPluginRegistrationService
{
    #region Query Operations

    /// <summary>
    /// Lists all plugin assemblies in the environment.
    /// </summary>
    /// <param name="assemblyNameFilter">Optional filter by assembly name.</param>
    /// <param name="options">Filtering options (hidden steps, Microsoft assemblies).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginAssemblyInfo>> ListAssembliesAsync(
        string? assemblyNameFilter = null,
        PluginListOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all plugin packages in the environment.
    /// </summary>
    /// <param name="packageNameFilter">Optional filter by package name or unique name.</param>
    /// <param name="options">Filtering options (hidden steps, Microsoft assemblies).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginPackageInfo>> ListPackagesAsync(
        string? packageNameFilter = null,
        PluginListOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all assemblies contained in a plugin package.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginAssemblyInfo>> ListAssembliesForPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all plugin types for a package by querying through the package's assemblies.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginTypeInfo>> ListTypesForPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all plugin types for an assembly.
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginTypeInfo>> ListTypesForAssemblyAsync(
        Guid assemblyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all processing steps for a plugin type.
    /// </summary>
    /// <param name="pluginTypeId">The plugin type ID.</param>
    /// <param name="options">Filtering options (hidden steps, Microsoft assemblies).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginStepInfo>> ListStepsForTypeAsync(
        Guid pluginTypeId,
        PluginListOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all images for a processing step.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<List<PluginImageInfo>> ListImagesForStepAsync(
        Guid stepId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists available SDK messages, optionally filtered by name.
    /// </summary>
    /// <param name="filter">Optional substring filter applied to the message name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Sorted list of matching message names.</returns>
    Task<List<string>> ListMessagesAsync(
        string? filter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns attribute metadata for an entity, without the columns Dataverse derives from another one.
    /// </summary>
    /// <param name="entityLogicalName">The logical name of the entity.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Sorted list of attribute metadata.</returns>
    Task<List<AttributeMetadataInfo>> ListEntityAttributesAsync(
        string entityLogicalName,
        CancellationToken cancellationToken = default);

    #endregion

    #region Lookup Operations

    /// <summary>
    /// Gets an assembly by name.
    /// </summary>
    /// <param name="name">The assembly name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when the name matches more than one assembly; the message lists each
    /// candidate's id and version.
    /// </exception>
    Task<PluginAssemblyInfo?> GetAssemblyByNameAsync(
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets an assembly by ID.
    /// </summary>
    /// <param name="id">The assembly ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<PluginAssemblyInfo?> GetAssemblyByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a plugin package by name or unique name.
    /// </summary>
    /// <param name="name">The package name or unique name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<PluginPackageInfo?> GetPackageByNameAsync(
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a plugin package by ID.
    /// </summary>
    /// <param name="id">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<PluginPackageInfo?> GetPackageByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a plugin type by name or ID.
    /// </summary>
    /// <param name="nameOrId">The plugin type name or ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when a name matches more than one plugin type; the message lists each
    /// candidate's id, assembly and assembly version.
    /// </exception>
    Task<PluginTypeInfo?> GetPluginTypeByNameOrIdAsync(
        string nameOrId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a processing step by name or ID.
    /// </summary>
    /// <param name="nameOrId">The step name or ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when a name matches more than one step; the message lists the candidate ids.
    /// </exception>
    Task<PluginStepInfo?> GetStepByNameOrIdAsync(
        string nameOrId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a step image by name or ID.
    /// </summary>
    /// <param name="nameOrId">The image name or ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when a name matches more than one image; the message lists the candidate ids
    /// and the parent step of each.
    /// </exception>
    Task<PluginImageInfo?> GetImageByNameOrIdAsync(
        string nameOrId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the SDK message ID for a message name.
    /// </summary>
    /// <param name="messageName">The message name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Guid?> GetSdkMessageIdAsync(
        string messageName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the SDK message filter ID for a message and entity combination.
    /// </summary>
    /// <param name="messageId">The message ID.</param>
    /// <param name="primaryEntity">The primary entity logical name.</param>
    /// <param name="secondaryEntity">Optional secondary entity logical name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Guid?> GetSdkMessageFilterIdAsync(
        Guid messageId,
        string primaryEntity,
        string? secondaryEntity = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the assembly ID for an assembly that is part of a plugin package.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="assemblyName">The assembly name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Guid?> GetAssemblyIdForPackageAsync(
        Guid packageId,
        string assemblyName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a plugin type by its fully qualified type name.
    /// </summary>
    /// <param name="typeName">The fully qualified type name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when the name matches more than one plugin type; the message lists each
    /// candidate's id, assembly and assembly version.
    /// </exception>
    Task<PluginTypeInfo?> GetPluginTypeByNameAsync(
        string typeName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a plugin type by its fully qualified type name, considering only types in an assembly of the given
    /// name when <paramref name="assemblyName"/> is set.
    /// </summary>
    /// <param name="typeName">The fully qualified type name.</param>
    /// <param name="assemblyName">The assembly name that narrows the lookup, or null for every assembly.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when more than one plugin type still matches; the message lists each
    /// candidate's id, assembly and assembly version.
    /// </exception>
    Task<PluginTypeInfo?> GetPluginTypeByNameAsync(
        string typeName,
        string? assemblyName,
        CancellationToken cancellationToken);

    /// <summary>Gets the only type with this name in the selected assembly.</summary>
    Task<PluginTypeInfo?> GetPluginTypeByNameAsync(string typeName, Guid assemblyId, CancellationToken cancellationToken);

    /// <summary>
    /// Gets a processing step by its display name.
    /// </summary>
    /// <param name="stepName">The step display name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// <c>Validation.InvalidValue</c> when the name matches more than one step; the message lists the candidate ids.
    /// </exception>
    Task<PluginStepInfo?> GetStepByNameAsync(
        string stepName,
        CancellationToken cancellationToken = default);

    #endregion

    /// <summary>Resolves a run-as selector uniquely without reading secure configuration.</summary>
    Task<Guid?> ResolveRunAsUserAsync(string? selector, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(selector) || selector.Equals("CallingUser", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<Guid?>(null);
        return Task.FromException<Guid?>(new PpdsException(ErrorCodes.Validation.InvalidValue,
            "This registration provider cannot verify the requested user identity."));
    }

    #region Create/Update Operations

    /// <summary>
    /// Read-only preflight for target-dependent step field capabilities. A null ID means create;
    /// an existing ID must be checked against that exact row. Providers must not assume a field
    /// is writable merely because its registration configuration supports it.
    /// </summary>
    Task ValidateStepFieldCapabilitiesAsync(PluginStepConfig config, Guid? existingStepId,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var desired = PluginRegistrationNormalizer.NormalizeStep(config, config.OperationIntent);
        return desired.ContainsKey("canUseReadOnlyConnection")
            ? Task.FromException(new PpdsException(ErrorCodes.Plugin.FieldCapabilityUnknown,
                "This registration provider cannot verify canUseReadOnlyConnection field capabilities."))
            : Task.CompletedTask;
    }

    /// <summary>
    /// Creates or updates a plugin assembly (for classic DLL assemblies only).
    /// For NuGet packages, use <see cref="UpsertPackageAsync"/> instead. Updating an existing assembly writes only its
    /// content; its name, isolation mode and source type stay as registered.
    /// </summary>
    /// <param name="name">The assembly name.</param>
    /// <param name="content">The assembly DLL content.</param>
    /// <param name="solutionName">Optional solution to add the assembly to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Guid> UpsertAssemblyAsync(
        string name,
        byte[] content,
        string? solutionName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content of the one plugin assembly with this ID (for classic DLL assemblies only).
    /// The record is never looked up by name, so a name other assemblies share cannot redirect the upload.
    /// The record keeps its own name, and the file must be that assembly: its assembly name must equal
    /// the record's name. An assembly owned by a plugin package is refused; update the package instead.
    /// </summary>
    /// <param name="assemblyId">The ID of the registered assembly to update.</param>
    /// <param name="content">The assembly DLL content.</param>
    /// <param name="solutionName">Optional solution to add the assembly to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The assembly ID.</returns>
    Task<Guid> UpdateAssemblyContentAsync(
        Guid assemblyId,
        byte[] content,
        string? solutionName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers a plugin assembly for the first time (classic DLL assemblies only), with a plugin type for
    /// each plug-in class in the file. All of it is created, or nothing. It never changes an existing
    /// assembly: a name that is taken is refused with <c>Operation.Duplicate</c>.
    /// </summary>
    /// <param name="content">The assembly DLL content. The assembly's name is read from it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new assembly's ID, and the classes left out because it is not known whether they are plug-ins.</returns>
    Task<NewAssemblyRegistration> RegisterNewAssemblyAsync(byte[] content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content of one existing plugin package chosen by an explicit selector (its ID,
    /// unique name or an unambiguous name). It never creates a package, and the selected package's
    /// stored artifact must have the same root .nuspec ID as the new file.
    /// </summary>
    /// <param name="existingSelector">The package ID, unique name or unambiguous name.</param>
    /// <param name="nupkgContent">The raw .nupkg file content.</param>
    /// <param name="solutionName">Optional solution unique name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The package ID.</returns>
    Task<Guid> UpdatePackageAsync(
        string existingSelector,
        byte[] nupkgContent,
        string? solutionName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates a plugin package (for NuGet packages).
    /// </summary>
    /// <param name="packageName">The expected package name. It must match the root .nuspec ID.</param>
    /// <param name="nupkgContent">The raw .nupkg file content.</param>
    /// <param name="solutionName">Solution to add the package to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The package ID.</returns>
    Task<Guid> UpsertPackageAsync(
        string packageName,
        byte[] nupkgContent,
        string? solutionName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Works out, without writing, how a package would be registered for the first time in a solution. Its name starts
    /// with the publisher's prefix and cannot be changed later. A package that is already registered is refused with
    /// <c>Operation.Duplicate</c>. The same package under another publisher is not refused, but named.
    /// </summary>
    /// <param name="nupkgContent">The raw .nupkg file content.</param>
    /// <param name="solutionName">The unique name of the unmanaged solution the package goes into.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<NewPackagePlan> ResolveNewPackageAsync(byte[] nupkgContent, string solutionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers a plugin package for the first time. It never changes an existing package: one that is already
    /// registered is refused with <c>Operation.Duplicate</c>.
    /// </summary>
    /// <param name="nupkgContent">The raw .nupkg file content.</param>
    /// <param name="solutionName">The unique name of the unmanaged solution the package goes into.</param>
    /// <param name="registeredName">The name from <see cref="ResolveNewPackageAsync"/>. When the package would get another one, nothing is uploaded.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<NewPackageRegistration> RegisterNewPackageAsync(byte[] nupkgContent, string solutionName, string registeredName, CancellationToken cancellationToken = default);

    /// <summary>Resolves the inspected artifact to one existing package or a verified new identity without writes.</summary>
    /// <param name="nupkgContent">Exact incoming package bytes.</param>
    /// <param name="solutionName">Optional solution unique name; required for creation.</param>
    /// <param name="existingSelector">Optional existing package GUID, unique name or unambiguous display name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter.</param>
    Task<PluginPackageResolution> ResolvePackageAsync(byte[] nupkgContent,
        string? solutionName = null, string? existingSelector = null,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
        => Task.FromException<PluginPackageResolution>(new PpdsException(ErrorCodes.Operation.NotSupported,
            "This registration service does not support verified package identity resolution."));

    /// <summary>Resolves existing package identity for cleanup; absence is not a plan to create a package.</summary>
    /// <param name="nupkgContent">Exact package bytes identifying the cleanup scope.</param>
    /// <param name="solutionName">Optional solution unique name; supplied solutions are verified.</param>
    /// <param name="existingSelector">Optional existing package selector; an explicit missing selector remains an error.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter.</param>
    Task<PluginPackageResolution> ResolvePackageForCleanupAsync(byte[] nupkgContent,
        string? solutionName = null, string? existingSelector = null,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
        => Task.FromException<PluginPackageResolution>(new PpdsException(ErrorCodes.Operation.NotSupported,
            "This registration service does not support verified package identity resolution for cleanup."));

    /// <summary>Revalidates an observation without selecting a new target or switching create/update mode.</summary>
    /// <param name="resolution">The original read-only identity observation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter.</param>
    Task ValidatePackageResolutionAsync(PluginPackageResolution resolution,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
        => Task.FromException(new PpdsException(ErrorCodes.Operation.NotSupported,
            "This registration service does not support verified package identity revalidation."));

    /// <summary>Uploads the exact inspected artifact after revalidating its bound target and operation.</summary>
    /// <param name="resolution">The original read-only identity observation.</param>
    /// <param name="nupkgContent">Exact package bytes bound to the observation.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter.</param>
    Task<Guid> UpsertResolvedPackageAsync(PluginPackageResolution resolution, byte[] nupkgContent,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
        => Task.FromException<Guid>(new PpdsException(ErrorCodes.Operation.NotSupported,
            "This registration service does not support uploads bound to a verified package identity."));

    /// <summary>Verifies the acknowledged upload by exact ID and bytes, returning its immutable post-upload observation.</summary>
    /// <param name="previous">The original pre-upload observation.</param>
    /// <param name="uploadedId">The exact ID acknowledged by the upload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional progress reporter.</param>
    Task<PluginPackageResolution> VerifyUploadedPackageAsync(PluginPackageResolution previous, Guid uploadedId,
        CancellationToken cancellationToken = default, IProgressReporter? progress = null)
        => Task.FromException<PluginPackageResolution>(new PpdsException(ErrorCodes.Operation.NotSupported,
            "This registration service does not support verification of an acknowledged package upload."));

    /// <summary>
    /// Returns the plugin type of that name in the assembly, creating it when it is missing. A plugin type is
    /// not a solution component of its own; it belongs to the solutions of its assembly (GH #2351).
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="typeName">The type name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Guid> UpsertPluginTypeAsync(
        Guid assemblyId,
        string typeName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates a processing step.
    /// </summary>
    /// <param name="eventHandlerId">The event handler ID (plugin type or service endpoint).</param>
    /// <param name="eventHandlerType">The event handler type: "pluginType" or "serviceEndpoint".</param>
    /// <param name="stepConfig">The step configuration.</param>
    /// <param name="messageId">The SDK message ID.</param>
    /// <param name="filterId">Optional SDK message filter ID.</param>
    /// <param name="solutionName">Optional solution name.</param>
    /// <param name="identity">
    /// Optional identity-based resolution from <see cref="PluginStepMatcher"/>. When <c>null</c> (ad-hoc
    /// registration and RPC) the step is only ever created: a step of that name on the event handler is refused
    /// with <c>Operation.Duplicate</c>. When non-null with a step id, that exact row is updated; when non-null with a null id, the
    /// step is force-created without any name lookup so a same-named-but-different-identity row is never
    /// hijacked.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Guid> UpsertStepAsync(
        Guid eventHandlerId,
        string eventHandlerType,
        PluginStepConfig stepConfig,
        Guid messageId,
        Guid? filterId,
        string? solutionName = null,
        StepIdentityResolution? identity = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates a step image.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="imageConfig">The image configuration.</param>
    /// <param name="messageName">The SDK message name (e.g., "Create", "Update", "SetState").</param>
    /// <param name="createOnly">Refuse a name the step's images already use, with <c>Operation.Duplicate</c>, instead of updating that image.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">Thrown when the message does not support images.</exception>
    Task<Guid> UpsertImageAsync(
        Guid stepId,
        PluginImageConfig imageConfig,
        string messageName,
        bool createOnly = false,
        CancellationToken cancellationToken = default);

    #endregion

    #region Delete Operations

    /// <summary>
    /// Deletes a step image.
    /// </summary>
    /// <param name="imageId">The image ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task DeleteImageAsync(Guid imageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a processing step (also deletes child images in parallel).
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task DeleteStepAsync(Guid stepId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The names of the data providers that use a plugin type, by the type's ID. Dataverse deletes a type that belongs to
    /// a package even when a data provider uses it, so check this before <see cref="DeletePluginTypeAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyDictionary<Guid, string>> ListDataProvidersByPluginTypeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a plugin type (only if it has no steps).
    /// </summary>
    /// <param name="pluginTypeId">The plugin type ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task DeletePluginTypeAsync(Guid pluginTypeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unregisters a step image by ID.
    /// </summary>
    /// <param name="imageId">The image ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing the name of the deleted image.</returns>
    Task<UnregisterResult> UnregisterImageAsync(Guid imageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unregisters a processing step and optionally its images.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="force">If true, cascade delete all child images. If false, fails when images exist.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing counts of deleted entities.</returns>
    Task<UnregisterResult> UnregisterStepAsync(Guid stepId, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unregisters a plugin type and optionally its steps and images.
    /// </summary>
    /// <param name="pluginTypeId">The plugin type ID.</param>
    /// <param name="force">If true, cascade delete all child steps and images. If false, fails when steps exist.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing counts of deleted entities.</returns>
    Task<UnregisterResult> UnregisterPluginTypeAsync(Guid pluginTypeId, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unregisters an assembly and optionally all its types, steps, and images.
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="force">If true, cascade delete all child entities. If false, fails when types with steps exist.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing counts of deleted entities.</returns>
    Task<UnregisterResult> UnregisterAssemblyAsync(Guid assemblyId, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unregisters a plugin package with its assemblies and types, and optionally their steps and images.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="force">If true, also deletes steps and images. If false, fails when types with steps exist, before anything is deleted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing counts of deleted entities.</returns>
    Task<UnregisterResult> UnregisterPackageAsync(Guid packageId, bool force = false, CancellationToken cancellationToken = default);

    #endregion

    #region Download Operations

    /// <summary>
    /// Downloads the binary content of a plugin assembly.
    /// </summary>
    /// <param name="assemblyId">The assembly ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Tuple containing the binary content and assembly name with .dll extension.</returns>
    /// <exception cref="PpdsException">Thrown when assembly has no content (e.g., source type is Disk or GAC).</exception>
    Task<(byte[] Content, string FileName)> DownloadAssemblyAsync(
        Guid assemblyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads the binary content of a plugin package.
    /// </summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Tuple containing the binary content and package name with .nupkg extension.</returns>
    /// <exception cref="PpdsException">Thrown when package has no content.</exception>
    Task<(byte[] Content, string FileName)> DownloadPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken = default);

    /// <summary>Downloads package content with optional byte progress.</summary>
    /// <param name="packageId">The package ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="progress">Optional download progress reporter.</param>
    /// <returns>The complete package and the established NuGet filename.</returns>
    Task<(byte[] Content, string FileName)> DownloadPackageAsync(
        Guid packageId,
        CancellationToken cancellationToken,
        IProgressReporter? progress)
        => DownloadPackageAsync(packageId, cancellationToken);

    #endregion

    #region Update Operations

    /// <summary>
    /// Updates a processing step with the specified changes.
    /// </summary>
    /// <param name="stepId">The step ID.</param>
    /// <param name="request">The update request containing properties to change.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">Thrown when the step is managed and not customizable.</exception>
    Task UpdateStepAsync(
        Guid stepId,
        StepUpdateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a step image with the specified changes.
    /// </summary>
    /// <param name="imageId">The image ID.</param>
    /// <param name="request">The update request containing properties to change.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>Preserves omitted fields using a fresh snapshot and conditional row-version update. Dataverse enforces managed customization rules.</remarks>
    Task UpdateImageAsync(
        Guid imageId,
        ImageUpdateRequest request,
        CancellationToken cancellationToken = default);

    #endregion

    #region Enable/Disable Operations

    /// <summary>
    /// Enables a plugin processing step.
    /// </summary>
    Task EnableStepAsync(Guid stepId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables a plugin processing step.
    /// </summary>
    Task DisableStepAsync(Guid stepId, CancellationToken cancellationToken = default);

    #endregion

    #region Solution Operations

    /// <summary>
    /// Refuses a solution that does not exist or is managed, so that nothing is written before the failure.
    /// </summary>
    /// <param name="solutionName">The solution unique name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PpdsException">The solution was not found, or it is managed.</exception>
    Task RequireUnmanagedSolutionAsync(string solutionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a component to a solution.
    /// </summary>
    /// <param name="componentId">The component ID.</param>
    /// <param name="componentType">The component type code.</param>
    /// <param name="solutionName">The solution unique name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task AddToSolutionAsync(
        Guid componentId,
        int componentType,
        string solutionName,
        CancellationToken cancellationToken = default);

    #endregion
}

/// <summary>
/// Request for updating a plugin step.
/// </summary>
/// <param name="Mode">Execution mode: Synchronous or Asynchronous.</param>
/// <param name="Stage">Pipeline stage: PreValidation, PreOperation, or PostOperation.</param>
/// <param name="Rank">Execution order (1-999999).</param>
/// <param name="FilteringAttributes">Comma-separated list of attributes that trigger the step.</param>
/// <param name="Description">Step description.</param>
/// <param name="CanBeBypassed">Whether this step can be bypassed via BypassBusinessLogicExecution.</param>
/// <param name="CanUseReadOnlyConnection">Whether this step can use a read-only database connection.</param>
/// <param name="InvocationSource">Pipeline invocation source: Parent or Child.</param>
public record StepUpdateRequest(
    string? Mode = null,
    string? Stage = null,
    int? Rank = null,
    string? FilteringAttributes = null,
    string? Description = null,
    bool? CanBeBypassed = null,
    bool? CanUseReadOnlyConnection = null,
    string? InvocationSource = null
)
{
    // Additional fields do not replace the established eight-argument constructor/Deconstruct.
    public string? UnsecureConfiguration { get; init; }
    public string? RunAsUser { get; init; }
    public bool? AsyncAutoDelete { get; init; }
    public IReadOnlyList<string>? ResetFields { get; init; }
    public string? Name { get; init; }
    public string? Deployment { get; init; }
}

/// <summary>
/// Request for updating a step image.
/// </summary>
/// <param name="Attributes">Comma-separated list of attributes to include in the image.</param>
/// <param name="Name">Image name.</param>
public record ImageUpdateRequest(
    string? Attributes = null,
    string? Name = null
)
{
    // Preserve the established two-argument constructor/Deconstruct.
    public string? Description { get; init; }
    public string? EntityAlias { get; init; }
    public string? MessagePropertyName { get; init; }
    public IReadOnlyList<string>? ResetFields { get; init; }
    public string? ImageType { get; init; }
}

/// <summary>
/// Attribute metadata for an entity field.
/// </summary>
public record AttributeMetadataInfo(
    string LogicalName,
    string DisplayName,
    string AttributeType
);
