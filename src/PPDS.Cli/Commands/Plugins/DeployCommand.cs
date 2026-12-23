using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Plugins.Extraction;
using PPDS.Cli.Plugins.Models;
using PPDS.Cli.Plugins.Registration;
using PPDS.Cli.Services;
using PPDS.Cli.Services.Plugins;

namespace PPDS.Cli.Commands.Plugins;

/// <summary>
/// Deploy plugin registrations to a Dataverse environment.
/// </summary>
public static class DeployCommand
{
    private const string InterruptedResultKey = "PPDS.InterruptedPluginDeployment";

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static Command Create()
    {
        var configOption = new Option<FileInfo>("--config")
        {
            Description = "Path to registrations.json",
            Required = true
        }.AcceptExistingOnly();

        var cleanOption = new Option<bool>("--clean")
        {
            Description = "Version 1.0/missing: delete orphaned steps. Version 2.0: delete only owned images not listed on " +
                "configured steps; orphaned steps are kept and reported as drift (exit 1) until removed with " +
                "'ppds plugins unregister step <step-id>' (add --cascade if it has images)",
            DefaultValueFactory = _ => false
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Preview changes without applying",
            DefaultValueFactory = _ => false
        };

        var command = new Command("deploy",
            "Deploy plugin registrations to environment. The registration file \"version\" selects the contract: " +
            "missing or 1.0 preserves omitted optional step/image properties on update (diff compares an omitted step filteringAttributes or image attributes against none, as 1.4.2 did, " +
            "and does not compare the others; to have deploy clear a field, remove it from the step or image and list it in resetFields); " +
            "2.0 resets omitted optional properties to PPDS defaults and re-reads the result with diff after a real deploy (verification drift exits 1; verification that could not be completed exits 12; a failed deploy exits with its own non-zero code, see the exit code table in the CLI README). " +
            "secureConfiguration is write-only under both versions: written when supplied, preserved when omitted, " +
            "never read back or compared, and it cannot be cleared by omitting it (supplying \"\" writes an empty value).")
        {
            configOption,
            PluginsCommandGroup.ProfileOption,
            EnvironmentConfirmation.Option,
            PluginsCommandGroup.EnvironmentOption,
            PluginsCommandGroup.SolutionOption,
            cleanOption,
            dryRunOption
        };

        // Add global options including output format
        GlobalOptions.AddToCommand(command);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var config = parseResult.GetValue(configOption)!;
            var profile = parseResult.GetValue(PluginsCommandGroup.ProfileOption);
            var environment = parseResult.GetValue(PluginsCommandGroup.EnvironmentOption);
            var solution = parseResult.GetValue(PluginsCommandGroup.SolutionOption);
            var clean = parseResult.GetValue(cleanOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var globalOptions = GlobalOptions.GetValues(parseResult);

            return await ExecuteAsync(config, profile, environment, solution, clean, dryRun, globalOptions, cancellationToken);
        });

        return command;
    }

    internal static async Task<int> ExecuteAsync(
        FileInfo configFile,
        string? profile,
        string? environment,
        string? solutionOverride,
        bool clean,
        bool dryRun,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<ServiceProvider>>? serviceProviderFactory = null,
        Func<string, CancellationToken, Task<byte[]>>? preflightPackageContentReader = null,
        IOutputWriter? outputWriter = null)
    {
        var writer = outputWriter ?? ServiceFactory.CreateOutputWriter(globalOptions);
        var results = new List<DeploymentResult>();

        try
        {
            // Load configuration
            var configJson = await File.ReadAllTextAsync(configFile.FullName, cancellationToken);
            var config = PluginRegistrationJson.Deserialize(configJson);

            if (config.Version == PluginRegistrationContract.ReconciliationVersion && clean)
                PluginImagePruningService.ValidateAuthority(config.Assemblies, cancellationToken);

            var configuredCustomApiCount = (config?.CustomApis?.Count ?? 0)
                + (config?.Assemblies?.Sum(assembly => assembly.CustomApis?.Count ?? 0) ?? 0);

            if ((config?.Assemblies == null || config.Assemblies.Count == 0) && configuredCustomApiCount == 0)
            {
                writer.WriteError(new StructuredError(
                    ErrorCodes.Validation.InvalidValue,
                    "No assemblies found in configuration file.",
                    Target: configFile.Name));
                return ExitCodes.InvalidArguments;
            }

            // Validate configuration
            config!.Validate();

            var configDir = configFile.DirectoryName ?? ".";

            // Validate and buffer every configured artifact before authentication, environment
            // resolution, or any Dataverse request. The retained package bytes are the exact
            // bytes later inspected and uploaded, so one failing assembly aborts the entire
            // configuration without partially applying a later assembly or Custom API.
            var deploymentPreflights = await PreflightAssembliesAsync(
                config.Assemblies,
                configDir,
                cancellationToken,
                preflightPackageContentReader);

            // Connect to Dataverse
            cancellationToken.ThrowIfCancellationRequested();
            await using var serviceProvider = serviceProviderFactory == null
                ? await ProfileServiceFactory.CreateFromProfilesAsync(
                    profile,
                    environment,
                    globalOptions.Verbose,
                    globalOptions.Debug,
                    ProfileServiceFactory.DefaultDeviceCodeCallback,
                    cancellationToken)
                : await serviceProviderFactory(cancellationToken);
            if (!dryRun)
                await EnvironmentConfirmation.EnsureAsync(serviceProvider, "plugins.deploy", globalOptions, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var registrationService = serviceProvider.GetRequiredService<IPluginRegistrationService>();

            // A component is added to its solution after it is written, so every solution is checked first (GH #2362).
            foreach (var solution in SolutionNames(config, solutionOverride))
                await registrationService.RequireUnmanagedSolutionAsync(solution, cancellationToken);

            deploymentPreflights = await ResolvePackageIdentitiesAsync(registrationService,
                deploymentPreflights, solutionOverride, cancellationToken);
            var packageResolutions = PackageResolutions(deploymentPreflights);
            PluginImagePruningPlan? imageCleanupPlan = null;
            if (config.Version == PluginRegistrationContract.ReconciliationVersion && clean)
                imageCleanupPlan = await PluginImagePruningService.PlanAsync(registrationService, config.Assemblies,
                    packageResolutions, cancellationToken);
            await PluginRegistrationPlanningService.ValidateRunAsUsersAsync(registrationService, config.Assemblies ?? [], cancellationToken);
            await PluginRegistrationPlanningService.ValidateStepFieldCapabilitiesAsync(registrationService, config.Assemblies ?? [],
                packageResolutions, cancellationToken);
            var customApiService = serviceProvider.GetRequiredService<ICustomApiService>();
            var customApiPlans = await PlanCustomApisAsync(registrationService, customApiService, config, cancellationToken);

            if (!globalOptions.IsJsonMode)
            {
                var connectionInfo = serviceProvider.GetRequiredService<ResolvedConnectionInfo>();
                ConsoleHeader.WriteConnectedAs(connectionInfo);
                Console.Error.WriteLine();

                if (dryRun)
                {
                    Console.Error.WriteLine("[Dry-Run Mode] No changes will be applied.");
                    Console.Error.WriteLine();
                }
            }


            if (config.Assemblies != null)
            {
                for (var index = 0; index < config.Assemblies.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var assemblyConfig = config.Assemblies[index];
                    var result = await DeployAssemblyAsync(
                        registrationService,
                        assemblyConfig,
                        configDir,
                        solutionOverride,
                        clean,
                        dryRun,
                        globalOptions,
                        cancellationToken,
                        deploymentPreflight: deploymentPreflights[index],
                        imagePruningPlan: imageCleanupPlan?.ForAssembly(assemblyConfig.Name), deferImagePruning: true);

                    results.Add(result);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Root-level APIs can intentionally target an already registered type. APIs nested
            // under an assembly are owned by that deployment and must not bind to a stale
            // Dataverse type when the corresponding preflight or deployment failed.
            var allCustomApis = new List<(CustomApiConfig Api, Guid? AssemblyId)>();
            foreach (var api in config.CustomApis ?? [])
            {
                allCustomApis.Add((api, null));
            }

            allCustomApis.AddRange(SelectAssemblyCustomApisForDeployment(config.Assemblies, results));

            // Deploy custom APIs
            if (allCustomApis.Count > 0)
            {
                // Dataverse registers a package's types itself; only a single assembly's types are registered here.
                var singleAssemblyIds = results.Select(result => result.TargetIdentity)
                    .Where(identity => identity is { PackageId: null }).Select(identity => identity!.AssemblyId).ToHashSet();
                await DeployCustomApisAsync(
                    registrationService,
                    customApiService,
                    allCustomApis,
                    customApiPlans,
                    api => solutionOverride ?? config.Assemblies?.FirstOrDefault(a => a.CustomApis?.Contains(api) == true)?.Solution,
                    results,
                    singleAssemblyIds,
                    DeployedTypeNames(config.Assemblies ?? [], results),
                    dryRun,
                    globalOptions,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // The full cleanup plan existed before all writes. Apply only after ordinary deployment succeeds.
            if (imageCleanupPlan is not null && results.All(r => r.Success))
            {
                if (!dryRun)
                    imageCleanupPlan = imageCleanupPlan.WithVerifiedPackages(results
                        .Select(r => r.PackageResolution).OfType<PluginPackageResolution>());
                var cleanup = dryRun ? new PluginImagePruningResult(imageCleanupPlan) { Success = true, Status = "preview-only" }
                    : await PluginImagePruningService.ApplyAsync(registrationService, imageCleanupPlan, cancellationToken);
                foreach (var result in results) AttachImageCleanup(result, cleanup);
            }

            // Opt-in reconciliation verifies stored nonsecret state after acknowledged writes.
            // Only an explicit v2 cleanup plan authorizes image deletions; remaining extras stay drift.
            PluginDiffResult? verification = null;
            if (config.Version == PluginRegistrationContract.ReconciliationVersion && dryRun)
                foreach (var result in results) result.ReconciliationStatus = "preview-only";
            if (config.Version == PluginRegistrationContract.ReconciliationVersion && !dryRun && results.All(r => r.Success))
            {
                verification = await new PluginDiffService(registrationService).CompareAsync(
                    config, includeHidden: true, cancellationToken: cancellationToken,
                    targets: results.Select(r => r.TargetIdentity
                        ?? throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                            "Deployment completed without a bound assembly identity for verification.")).ToArray());
                for (var index = 0; index < results.Count; index++)
                {
                    results[index].ReconciliationStatus = verification.Status;
                    results[index].Verification = verification.Assemblies[index];
                    results[index].VerificationScope = verification.Coverage;
                }
            }
            var completed = results.All(r => r.Success) && (verification is null || verification.IsComplete && !verification.HasDrift);

            if (globalOptions.IsJsonMode)
            {
                writer.WriteResult(new CommandResult<List<DeploymentResult>> { Success = completed, Data = results });
            }
            else
            {
                Console.Error.WriteLine();
                foreach (var plan in results.Where(r => r.ReconciliationPlan is not null).SelectMany(r => r.ReconciliationPlan!))
                    Console.Error.WriteLine($"  Reconciliation plan {plan.Path}: {plan.Field} -> {plan.Intent}");
                var totalCreated = results.Sum(r => r.StepsCreated + r.ImagesCreated);
                var totalUpdated = results.Sum(r => r.StepsUpdated + r.ImagesUpdated);
                var totalDeleted = results.Sum(r => r.StepsDeleted + r.ImagesDeleted);

                if (dryRun)
                {
                    // imagesDeleted counts acknowledged deletes only, so a preview would otherwise show 0.
                    var planned = results.Select(r => r.ImageCleanup).OfType<PluginImagePruningResult>()
                        .SelectMany(c => c.Plan.Images).ToList();
                    foreach (var line in PluginImagePruningService.DescribePlannedDeletions(planned))
                        Console.Error.WriteLine(line);
                    Console.Error.WriteLine($"Dry-run complete (planned, not performed): {totalCreated} would be created, " +
                        $"{totalUpdated} updated, {totalDeleted + planned.Count} deleted");
                }
                else
                    Console.Error.WriteLine($"Deployment complete: {totalCreated} created, {totalUpdated} updated, {totalDeleted} deleted");
                if (verification is not null)
                {
                    Console.Error.WriteLine($"Nonsecret reconciliation verification: {verification.Status}; no rollback was attempted.");
                    foreach (var line in DescribeVerificationGaps(verification, configFile.Name))
                        Console.Error.WriteLine(line);
                }
                foreach (var line in PluginLegacyPreservationService.DescribeNotice(
                             results.SelectMany(r => r.PreservedLegacyValues ?? []).ToList(), includeValues: false))
                    Console.Error.WriteLine(line);
                if (results.Any(r => !r.Success)) WriteRetainedOutcomes(results);
            }

            if (results.Any(r => !r.Success))
                return FailureExitCode(results, ExitCodes.Failure);
            return verification?.ExitCode ?? ExitCodes.Success;
        }
        catch (OperationCanceledException ex) when (ExceptionMapper.WasCancelled(ex, cancellationToken))
        {
            if (GetInterruptedResult(ex) is { } interrupted && !results.Contains(interrupted)) results.Add(interrupted);
            if (PluginImagePruningService.InterruptedResult(ex) is { } cleanup)
                foreach (var result in results) AttachImageCleanup(result, cleanup);
            foreach (var result in results.Where(r => !r.Success)) result.ErrorCode ??= ErrorCodes.Operation.Cancelled;
            if (!globalOptions.IsJsonMode) WriteRetainedOutcomes(results);
            writer.WriteResult(new CommandResult<List<DeploymentResult>>
            {
                Success = false, Data = results,
                Error = new StructuredError(ErrorCodes.Operation.Cancelled,
                    "Deployment cancelled. Acknowledged and unknown registration effects are retained; no rollback was attempted.")
            });
            return FailureExitCode(results, ExitCodes.Failure);
        }
        catch (Exception ex)
        {
            if (PluginImagePruningService.InterruptedResult(ex) is { } cleanup)
                foreach (var result in results) AttachImageCleanup(result, cleanup);
            if (!globalOptions.IsJsonMode) WriteRetainedOutcomes(results);
            var error = ExceptionMapper.Map(ex, context: "deploying plugins", debug: globalOptions.Debug);
            foreach (var result in results.Where(r => !r.Success)) result.ErrorCode ??= error.Code;
            if (results.Count == 0) writer.WriteError(error);
            else writer.WriteResult(new CommandResult<List<DeploymentResult>> { Success = false, Data = results, Error = error });
            return FailureExitCode(results, ExceptionMapper.ToExitCode(ex));
        }
    }

    /// <summary>
    /// The exit code of a failed deployment: 12 when a write for one of the assemblies is not confirmed, whatever else
    /// failed, because the environment has to be looked at first; otherwise <paramref name="other"/>.
    /// </summary>
    private static int FailureExitCode(IEnumerable<DeploymentResult> results, int other)
        => results.Any(r => r.ErrorCode is { } code && ErrorExitCodes.Of(code) == ExitCodes.Incomplete) ? ExitCodes.Incomplete : other;

    /// <summary>
    /// Resolves and buffers every configured deployment artifact as one local, fail-closed phase.
    /// </summary>
    internal static async Task<IReadOnlyList<AssemblyDeploymentPreflight>> PreflightAssembliesAsync(
        IReadOnlyList<PluginAssemblyConfig>? assemblies,
        string configDir,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<byte[]>>? packageContentReader = null,
        bool checkImageNames = true)
    {
        if (assemblies == null || assemblies.Count == 0)
            return [];

        var pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var configuredPaths = new HashSet<string>(pathComparer);
        var packagePathsById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var preflights = new List<AssemblyDeploymentPreflight>(assemblies.Count);

        foreach (var assembly in assemblies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PluginRegistrationPlanningService.ValidateAssembly(assembly, cancellationToken, checkImageNames);
            var assemblyPath = ResolveAssemblyPath(assembly, configDir);
            if (assemblyPath == null || !File.Exists(assemblyPath))
            {
                throw new FileNotFoundException(
                    $"Assembly file not found: {assembly.Path ?? assembly.PackagePath}");
            }

            var canonicalPath = Path.GetFullPath(assemblyPath);
            if (!configuredPaths.Add(canonicalPath))
            {
                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"Deployment artifact '{canonicalPath}' is configured more than once. " +
                    "Each package or assembly path must appear exactly once. No changes were applied.");
            }

            var artifactBytes = packageContentReader == null
                ? await File.ReadAllBytesAsync(canonicalPath, cancellationToken)
                : await packageContentReader(canonicalPath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!string.Equals(assembly.Type, "Nuget", StringComparison.OrdinalIgnoreCase))
            {
                PluginRegistrationService.EnsureFileIsAssembly(artifactBytes, assembly.Name);
                preflights.Add(new AssemblyDeploymentPreflight(assembly, canonicalPath, artifactBytes));
                continue;
            }

            var packageName = PluginPackageMetadataReader.Read(artifactBytes).Id;
            var packageAssemblyName = NupkgExtractor.InspectConfiguredAssemblyIdentity(
                artifactBytes,
                canonicalPath,
                assembly);

            if (!string.Equals(assembly.Name, packageAssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                throw new PpdsException(
                    ErrorCodes.Plugin.PackageAssemblyMismatch,
                    $"Configured assembly '{assembly.Name}' does not match the package's primary assembly " +
                    $"'{packageAssemblyName}' in '{Path.GetFileName(canonicalPath)}'. No package was uploaded. " +
                    "Re-run 'ppds plugins extract' for this package or correct assemblies[].name before deploying.");
            }

            if (packagePathsById.TryGetValue(packageName, out var existingPath))
            {
                throw new PpdsException(
                    ErrorCodes.Validation.InvalidValue,
                    $"NuGet package ID '{packageName}' is configured from both '{existingPath}' and " +
                    $"'{canonicalPath}'. Each package ID must have one deployment source. No changes were applied.");
            }

            packagePathsById.Add(packageName, canonicalPath);
            preflights.Add(new AssemblyDeploymentPreflight(
                assembly,
                canonicalPath,
                artifactBytes,
                packageName,
                packageAssemblyName));
        }

        return preflights;
    }

    private static IEnumerable<string> SolutionNames(PluginRegistrationConfig config, string? solutionOverride)
        => (solutionOverride is null ? (config.Assemblies ?? []).Select(a => a.Solution) : [solutionOverride])
            .OfType<string>().Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bind every package before the first assembly, package, or Custom API write.</summary>
    internal static async Task<IReadOnlyList<AssemblyDeploymentPreflight>> ResolvePackageIdentitiesAsync(
        IPluginRegistrationService service, IReadOnlyList<AssemblyDeploymentPreflight> preflights,
        string? solutionOverride, CancellationToken cancellationToken)
    {
        var resolved = new List<AssemblyDeploymentPreflight>(preflights.Count);
        foreach (var preflight in preflights)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preflight.PackageName is null || preflight.PackageResolution is not null)
            {
                resolved.Add(preflight);
                continue;
            }
            var resolution = await service.ResolvePackageAsync(preflight.ArtifactBytes,
                solutionOverride ?? preflight.Assembly.Solution, null, cancellationToken, null);
            resolved.Add(preflight with { PackageResolution = resolution });
        }
        PluginRegistrationPlanningService.ValidatePackageIdentityBatch(
            resolved.Select(p => p.PackageResolution).OfType<PluginPackageResolution>().ToArray(), cancellationToken);
        return resolved;
    }

    private static IReadOnlyDictionary<string, PluginPackageResolution> PackageResolutions(
        IEnumerable<AssemblyDeploymentPreflight> preflights) => preflights
        .Where(p => p.PackageResolution is not null)
        .ToDictionary(p => p.Assembly.Name, p => p.PackageResolution!, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Deploys a single assembly's types, steps, and images. Steps are matched to the environment by
    /// functional identity (<see cref="PluginStepMatcher"/>) rather than by mutable display name, so an
    /// environment holding two same-named steps is disambiguated instead of aborting, and each write
    /// targets the correct row.
    /// </summary>
    /// <remarks><c>internal</c> for direct unit-test access (InternalsVisibleTo PPDS.Cli.Tests).</remarks>
    internal static async Task<DeploymentResult> DeployAssemblyAsync(
        IPluginRegistrationService service,
        PluginAssemblyConfig assemblyConfig,
        string configDir,
        string? solutionOverride,
        bool clean,
        bool dryRun,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<byte[]>>? packageContentReader = null,
        AssemblyDeploymentPreflight? deploymentPreflight = null,
        PluginImagePruningPlan? imagePruningPlan = null,
        bool deferImagePruning = false)
    {
        var result = new DeploymentResult
        {
            AssemblyName = assemblyConfig.Name,
            DryRun = dryRun,
            Success = true
        };

        if (assemblyConfig.OperationIntent == RegistrationOperationIntent.Reconcile)
            result.ReconciliationPlan = PluginReconciliationPlanService.Describe(assemblyConfig, cancellationToken);

        var calls = new PluginMutationJournal("call");
        var solution = solutionOverride ?? assemblyConfig.Solution;
        // Keep earlier per-step diagnostics even if a later operation also fails.
        // What is being written, to name it when Dataverse refuses it.
        string? writing = null;
        var stepErrors = new List<string>();
        string? stepErrorCode = null;
        var legacyInputs = new List<LegacyPreservationInput>();

        try
        {
            if (!globalOptions.IsJsonMode)
                Console.Error.WriteLine($"Deploying assembly: {assemblyConfig.Name}");

            deploymentPreflight ??= (await PreflightAssembliesAsync(
                [assemblyConfig],
                configDir,
                cancellationToken,
                packageContentReader))[0];
            if (!ReferenceEquals(deploymentPreflight.Assembly, assemblyConfig))
            {
                throw new ArgumentException(
                    "The deployment preflight does not belong to the supplied assembly configuration.",
                    nameof(deploymentPreflight));
            }

            deploymentPreflight = (await ResolvePackageIdentitiesAsync(service,
                [deploymentPreflight], solutionOverride, cancellationToken))[0];
            var packageResolutions = PackageResolutions([deploymentPreflight]);

            cancellationToken.ThrowIfCancellationRequested();

            if (clean && assemblyConfig.OperationIntent is not (RegistrationOperationIntent.Patch or RegistrationOperationIntent.Deploy or RegistrationOperationIntent.Reconcile))
                throw new PpdsException(ErrorCodes.Validation.InvalidValue, "Unsupported cleanup registration contract.");
            if (clean && assemblyConfig.OperationIntent == RegistrationOperationIntent.Reconcile)
                imagePruningPlan ??= await PluginImagePruningService.PlanAsync(service, [assemblyConfig],
                    packageResolutions, cancellationToken);

            await PluginRegistrationPlanningService.ValidateRunAsUsersAsync(service, [assemblyConfig], cancellationToken);
            await PluginRegistrationPlanningService.ValidateStepFieldCapabilitiesAsync(service, [assemblyConfig],
                packageResolutions, cancellationToken);

            // Deploy assembly or package based on type
            Guid assemblyId;
            if (string.Equals(assemblyConfig.Type, "Nuget", StringComparison.OrdinalIgnoreCase))
            {
                // For NuGet packages, upload the entire .nupkg to pluginpackage entity
                var packageBytes = deploymentPreflight.ArtifactBytes;
                var packageName = deploymentPreflight.PackageName!;
                var packageAssemblyName = deploymentPreflight.PackageAssemblyName!;
                var resolution = deploymentPreflight.PackageResolution
                    ?? throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                        "Package deployment requires a resolved registration identity.");

                Guid packageId;
                if (dryRun)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    packageId = resolution.ExistingPackageId ?? Guid.NewGuid();
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  [Dry-Run] Would {(resolution.IsCreate ? "create" : "update")} package: {resolution.RegisteredName}");
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    packageId = await calls.RunAsync("pluginpackage", "upsert", "package", resolution.ExistingPackageId,
                        () => service.UpsertResolvedPackageAsync(resolution, packageBytes, cancellationToken, null), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    var verified = await service.VerifyUploadedPackageAsync(resolution, packageId, cancellationToken, null);
                    result.PackageResolution = verified;
                    if (imagePruningPlan is not null)
                        imagePruningPlan = imagePruningPlan.WithVerifiedPackages([verified]);
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  Package registered: {packageId}");
                }

                // Get the assembly ID from the package (Dataverse creates it automatically)
                // Use the inspected manifest name so config casing cannot affect lookup.
                cancellationToken.ThrowIfCancellationRequested();
                var pkgAssemblyId = await service.GetAssemblyIdForPackageAsync(
                    packageId,
                    packageAssemblyName,
                    cancellationToken);
                if (pkgAssemblyId == null && !dryRun)
                {
                    var recoveryGuidance =
                        $"The uploaded package ID is {packageId}. Inspect it with " +
                        $"'ppds plugins get package {packageId:D}'. " +
                        $"Use 'ppds plugins list --package {resolution.RegisteredUniqueName ?? resolution.RegisteredName}' to inspect materialized assemblies. " +
                        "If Dataverse has materialized the assembly, re-run deploy. If the package is incomplete " +
                        "and cleanup is appropriate, 'ppds plugins unregister package' is destructive and must " +
                        "be run separately with normal environment confirmation. PPDS did not attempt automatic cleanup.";
                    throw new PpdsException(
                        ErrorCodes.Plugin.PackageAssemblyUnavailableAfterUpload,
                        $"Package '{packageName}' ({packageId}) was uploaded, but Dataverse did not return its " +
                        $"expected assembly '{packageAssemblyName}'. The package may now be partially deployed.",
                        new Dictionary<string, object>
                        {
                            ["recoveryGuidance"] = recoveryGuidance,
                            ["packageName"] = packageName,
                            ["packageId"] = packageId,
                            ["assemblyName"] = packageAssemblyName
                        });
                }
                // In dry-run mode for new packages, the assembly won't exist yet - use a placeholder ID
                assemblyId = pkgAssemblyId ?? Guid.NewGuid();
                result.TargetIdentity = new PluginAssemblyIdentity(assemblyId, packageId);
            }
            else
            {
                // For classic assemblies, upload the DLL directly
                var assemblyBytes = deploymentPreflight.ArtifactBytes;

                if (dryRun)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var existing = await service.GetAssemblyByNameAsync(assemblyConfig.Name, cancellationToken);
                    assemblyId = existing?.Id ?? Guid.NewGuid();
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  [Dry-Run] Would {(existing == null ? "create" : "update")} assembly");
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    assemblyId = await calls.RunAsync("pluginassembly", "upsert", "assembly", null,
                        () => service.UpsertAssemblyAsync(assemblyConfig.Name, assemblyBytes, solution, cancellationToken), cancellationToken);
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  Assembly registered: {assemblyId}");
                }
            }

            result.TargetIdentity ??= new PluginAssemblyIdentity(assemblyId, null);
            // Get existing types and steps
            cancellationToken.ThrowIfCancellationRequested();
            var existingTypes = await service.ListTypesForAssemblyAsync(assemblyId, cancellationToken);

            // Build a duplicate-aware type lookup. TypeName is typically the fully qualified
            // name, but collisions can happen (e.g., the same class name under different
            // namespaces or zombie types left from historical registrations). We surface the
            // conflict to the user instead of aborting with ArgumentException deep in LINQ.
            var existingTypeMap = new Dictionary<string, PluginTypeInfo>(StringComparer.Ordinal);
            var typeCollisions = new Dictionary<string, List<PluginTypeInfo>>(StringComparer.Ordinal);
            foreach (var typeInfo in existingTypes)
            {
                if (existingTypeMap.TryGetValue(typeInfo.TypeName, out var firstSeen))
                {
                    if (!typeCollisions.TryGetValue(typeInfo.TypeName, out var group))
                    {
                        group = [firstSeen];
                        typeCollisions[typeInfo.TypeName] = group;
                    }
                    group.Add(typeInfo);
                }
                else
                {
                    existingTypeMap[typeInfo.TypeName] = typeInfo;
                }
            }

            if (typeCollisions.Count > 0)
            {
                var details = string.Join("; ", typeCollisions.Select(c =>
                    $"'{c.Key}' appears {c.Value.Count} times (ids: {string.Join(", ", c.Value.Select(t => t.Id))})"));
                throw new PpdsException(
                    ErrorCodes.Operation.Duplicate,
                    $"Assembly '{assemblyConfig.Name}' has duplicate plugin type names in the environment. " +
                    $"Please disambiguate manually before re-deploying. Conflicts: {details}");
            }

            // Gather existing (type, step) pairs and match them to configuration by functional
            // identity rather than by mutable display name. Two same-named steps (e.g., a PreOp/PostOp
            // pair the Plugin Registration Tool auto-named identically) no longer collapse or abort.
            var existingPairs = new List<(PluginTypeInfo Type, PluginStepInfo Step)>();
            foreach (var existingType in existingTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var steps = await service.ListStepsForTypeAsync(existingType.Id, cancellationToken: cancellationToken);
                foreach (var step in steps)
                    existingPairs.Add((existingType, step));
            }

            var configuredPairs = new List<(PluginTypeConfig Type, PluginStepConfig Step)>();
            foreach (var typeConfigForPair in assemblyConfig.Types)
                foreach (var stepConfigForPair in typeConfigForPair.Steps)
                    configuredPairs.Add((typeConfigForPair, stepConfigForPair));

            var matches = PluginStepMatcher.Match(
                configuredPairs,
                existingPairs,
                onResidualCollision: (id, configCount, envCount) =>
                    result.Warnings.Add(PluginStepMatcher.DescribeResidualCollision(id, configCount, envCount)));

            if (!globalOptions.IsJsonMode)
            {
                foreach (var warning in result.Warnings)
                    Console.Error.WriteLine($"  [!] Warning: {warning}");
            }

            // Map each configured step (by reference identity) to its matched environment step, if any.
            // A configured step with no match is force-created; a paired step updates that exact row.
            var envForConfigStep = new Dictionary<PluginStepConfig, PluginStepInfo?>(StepConfigReferenceComparer.Instance);
            foreach (var match in matches)
            {
                if (match.Config is not null)
                    envForConfigStep[match.Config] = match.Env;
            }

            // Deploy each type
            foreach (var typeConfig in assemblyConfig.Types)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writing = $"Type '{typeConfig.TypeName}'";

                // Upsert plugin type
                Guid typeId;
                if (dryRun)
                {
                    var typeExists = existingTypeMap.TryGetValue(typeConfig.TypeName, out var existing);
                    typeId = typeExists
                        ? existing!.Id
                        : Guid.NewGuid();
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  [Dry-Run] Would {(typeExists ? "reuse" : "register")} type: {typeConfig.TypeName}");
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    typeId = await calls.RunAsync("plugintype", "upsert", "type", null,
                        () => service.UpsertPluginTypeAsync(assemblyId, typeConfig.TypeName, cancellationToken), cancellationToken);
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  Type registered: {typeConfig.TypeName}");
                }

                // Deploy each step
                foreach (var stepConfig in typeConfig.Steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Resolve auto-generated name if not specified. Deploy writes this name to the
                    // matched row, so a renamed environment step converges back to the configured name.
                    stepConfig.Name ??= PluginStepMatcher.ResolveConfigName(typeConfig, stepConfig);
                    var stepName = stepConfig.Name;
                    writing = $"Step '{stepName}'";

                    // Lookup message and filter
                    cancellationToken.ThrowIfCancellationRequested();
                    var messageId = await service.GetSdkMessageIdAsync(stepConfig.Message, cancellationToken);
                    if (messageId == null)
                    {
                        var messageError = $"Step '{stepName}' was not deployed: Dataverse has no message named '{stepConfig.Message}'.";
                        stepErrors.Add(messageError);
                        stepErrorCode ??= ErrorCodes.Operation.NotFound;
                        if (!globalOptions.IsJsonMode)
                            Console.Error.WriteLine($"    [Error] {messageError}");
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    var filterId = await service.GetSdkMessageFilterIdAsync(
                        messageId.Value,
                        stepConfig.Entity,
                        stepConfig.SecondaryEntity,
                        cancellationToken);

                    // A specified entity that resolves no SDK message filter is a configuration error
                    // (typo, or unsupported message/entity combo) — the step can never be registered
                    // against that entity. Creating it anyway would produce a GLOBAL step whose
                    // read-back identity ("none") never matches this config identity, so every later
                    // deploy would force-create yet another duplicate (#1332). Only an intentionally
                    // global step (entity empty/"none") may proceed with a null filter.
                    if (filterId == null &&
                        (PluginStepIdentity.IsEntitySpecified(stepConfig.Entity) ||
                         PluginStepIdentity.IsEntitySpecified(stepConfig.SecondaryEntity)))
                    {
                        var stepError = $"Step '{stepName}' was not deployed: " +
                            PluginRegistrationService.DescribeMissingMessageFilter(
                                stepConfig.Message, stepConfig.Entity, stepConfig.SecondaryEntity);
                        stepErrors.Add(stepError);
                        stepErrorCode ??= ErrorCodes.Plugin.MessageFilterNotFound;

                        if (!globalOptions.IsJsonMode)
                            Console.Error.WriteLine($"    [Error] {stepError}");
                        continue;
                    }

                    var matchedEnvStep = envForConfigStep.TryGetValue(stepConfig, out var env) ? env : null;
                    var isNew = matchedEnvStep is null;

                    // Identity-based resolution: paired -> update that exact GUID; missing -> force-create
                    // (a null id skips the name lookup so a same-named different-identity row is never hijacked).
                    var resolution = new StepIdentityResolution(matchedEnvStep?.Id);

                    Guid stepId;
                    if (dryRun)
                    {
                        stepId = matchedEnvStep?.Id ?? Guid.NewGuid();
                        if (!globalOptions.IsJsonMode)
                            Console.Error.WriteLine($"    [Dry-Run] Would {(isNew ? "create" : "update")} step: {stepName}");

                        if (isNew) result.StepsCreated++;
                        else result.StepsUpdated++;
                    }
                    else
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        stepId = await calls.RunAsync("sdkmessageprocessingstep", "upsert", "step", matchedEnvStep?.Id, () => service.UpsertStepAsync(typeId, "pluginType", stepConfig, messageId.Value, filterId, solution, resolution, cancellationToken), cancellationToken);
                        if (!globalOptions.IsJsonMode)
                            Console.Error.WriteLine($"    Step {(isNew ? "created" : "updated")}: {stepName}");

                        if (isNew) result.StepsCreated++;
                        else result.StepsUpdated++;
                    }

                    // Existing steps have real IDs in both modes. Read their image inventory so
                    // preview counts match deployment; only new steps lack a queryable ID.
                    cancellationToken.ThrowIfCancellationRequested();
                    var existingImages = isNew
                        ? []
                        : await service.ListImagesForStepAsync(stepId, cancellationToken);
                    // Same pairing rule as diff and pruning; the write path's server-side lookup also ignores case.
                    var existingImageNames = existingImages.Select(i => i.Name).ToHashSet(PluginImageNames.Comparer);

                    // Legacy files preserve omitted optional values. Only capture the rows already read here;
                    // the advisory is computed after every write for this assembly, fully isolated.
                    if (matchedEnvStep is not null && stepConfig.OperationIntent != RegistrationOperationIntent.Reconcile)
                        legacyInputs.Add(new(PluginLegacyPreservationService.StepPath(assemblyConfig.Name, typeConfig.TypeName, stepName),
                            stepConfig, matchedEnvStep, existingImages));

                    foreach (var imageConfig in stepConfig.Images)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var imageIsNew = !existingImageNames.Contains(imageConfig.Name);
                        writing = $"Image '{imageConfig.Name}' of step '{stepName}'";

                        if (dryRun)
                        {
                            if (!globalOptions.IsJsonMode)
                                Console.Error.WriteLine($"      [Dry-Run] Would {(imageIsNew ? "create" : "update")} image: {imageConfig.Name}");

                            if (imageIsNew) result.ImagesCreated++;
                            else result.ImagesUpdated++;
                        }
                        else
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await calls.RunAsync("sdkmessageprocessingstepimage", "upsert", "image", null,
                                () => service.UpsertImageAsync(stepId, imageConfig, stepConfig.Message, cancellationToken: cancellationToken), cancellationToken);
                            if (!globalOptions.IsJsonMode)
                                Console.Error.WriteLine($"      Image {(imageIsNew ? "created" : "updated")}: {imageConfig.Name}");

                            if (imageIsNew) result.ImagesCreated++;
                            else result.ImagesUpdated++;
                        }
                    }
                }
            }

            writing = null;

            // Handle orphan cleanup if requested. Orphans are the environment steps the matcher could
            // not pair to any configured step; delete exactly those rows by GUID. When a step failed, delete
            // none: the orphan can be the live step that the failed one was meant to replace.
            if (clean && assemblyConfig.OperationIntent != RegistrationOperationIntent.Reconcile && stepErrors.Count == 0)
            {
                var orphanedSteps = matches.Where(m => m.IsOrphaned).Select(m => m.Env!).ToList();

                if (orphanedSteps.Count > 0)
                {
                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  Cleaning {orphanedSteps.Count} orphaned step(s)...");

                    foreach (var orphanStep in orphanedSteps)
                    {
                        writing = $"Step '{orphanStep.Name}' was not deleted";
                        if (dryRun)
                        {
                            if (!globalOptions.IsJsonMode)
                                Console.Error.WriteLine($"    [Dry-Run] Would delete step: {orphanStep.Name}");
                            result.StepsDeleted++;
                        }
                        else
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await calls.RunAsync("sdkmessageprocessingstep", "delete", "stepCleanup", orphanStep.Id, () => service.DeleteStepAsync(orphanStep.Id, cancellationToken), cancellationToken);
                            if (!globalOptions.IsJsonMode)
                                Console.Error.WriteLine($"    Deleted step: {orphanStep.Name}");
                            result.StepsDeleted++;
                        }
                    }
                }
            }
            else
            {
                // Without --clean, or after a failed step, we must not delete anything. But because a stage/mode change is now
                // delete+create, the old step lingers in the environment and STILL fires — with no other
                // signal. Surface orphans loudly so the operator knows to re-run with --clean.
                var orphanedSteps = matches.Where(m => m.IsOrphaned).Select(m => m.Env!).ToList();

                if (orphanedSteps.Count > 0)
                {
                    var reconcile = assemblyConfig.OperationIntent == RegistrationOperationIntent.Reconcile;
                    var descriptions = string.Join(
                        ", ",
                        orphanedSteps.Select(o => reconcile ? $"{o.Name} ({o.Stage}, {o.Mode}; id {o.Id:D})" : $"{o.Name} ({o.Stage}, {o.Mode})"));
                    var guidance = reconcile
                        ? "Version 2 --clean removes owned images only; it never deletes steps. Remove each orphaned step separately with " +
                          "'ppds plugins unregister step <step-id>' (add --cascade if the step has images). Until they are removed, " +
                          "version 2.0 deploy verification reports drift and exits 1."
                        : clean ? "--clean deleted no steps because a step failed. Correct it, then run the deployment again."
                        : "Re-run with --clean to remove them.";
                    var warning =
                        $"{orphanedSteps.Count} step(s) in the environment no longer match the configuration and were " +
                        $"left in place (they remain active): {descriptions}. {guidance}";

                    result.Warnings.Add(warning);

                    if (!globalOptions.IsJsonMode)
                        Console.Error.WriteLine($"  [!] Warning: {warning}");
                }
            }

            writing = null;

            // Per-step configuration errors fail the assembly (and the command exit code) even though
            // the remaining steps were still deployed.
            if (stepErrors.Count > 0)
            {
                result.Success = false;
                result.Error = string.Join("; ", stepErrors);
                result.ErrorCode = stepErrorCode;
            }
            if (clean && imagePruningPlan is not null && !deferImagePruning && result.Success)
            {
                var cleanup = dryRun ? new PluginImagePruningResult(imagePruningPlan) { Success = true, Status = "preview-only" }
                    : await PluginImagePruningService.ApplyAsync(service, imagePruningPlan, cancellationToken);
                AttachImageCleanup(result, cleanup);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex) when (ExceptionMapper.WasCancelled(ex, cancellationToken))
        {
            if (PluginImagePruningService.InterruptedResult(ex) is { } cleanup) AttachImageCleanup(result, cleanup);
            RetainFailedOutcomes(result, calls, ex);
            result.Status = "cancelled";
            result.ErrorCode = ErrorCodes.Operation.Cancelled;
            result.Error = "Deployment cancelled; no rollback was attempted.";
            ex.Data[InterruptedResultKey] = result;
            throw;
        }
        catch (Exception ex)
        {
            if (PluginImagePruningService.InterruptedResult(ex) is { } cleanup) AttachImageCleanup(result, cleanup);
            RetainFailedOutcomes(result, calls, ex);
            string failure;
            if (ex is PpdsException ppdsException)
            {
                // Says so when the write behind it was not answered.
                var known = ExceptionMapper.ForClient(ppdsException);
                failure = DataverseRefusal.Message(known);
                result.ErrorCode = known.ErrorCode;
                if (known.Context?.TryGetValue("recoveryGuidance", out var recovery) == true)
                    result.RecoveryGuidance = recovery?.ToString();
            }
            else
            {
                // Only Dataverse's own answer goes into the message; an unexpected error's text can hold anything.
                (string Code, string? Reason) error = DataverseRefusal.Find(ex) is { } refusal ? (DataverseRefusal.Code(refusal), DataverseRefusal.Reason(refusal))
                    : ExceptionMapper.ForClient(ex) is { } shown ? shown : (ErrorCodes.Operation.Internal, null);
                failure = error.Reason is null ? "Plugin deployment operation failed; see retained acknowledged and unknown effects."
                    : $"{(writing is null ? "" : $"{writing}: ")}{error.Reason}";
                result.ErrorCode = error.Code;
            }
            result.Error = string.Join("; ", stepErrors.Append(failure));

            if (!globalOptions.IsJsonMode)
            {
                Console.Error.WriteLine($"  Error: {result.Error}");
                if (!string.IsNullOrWhiteSpace(result.RecoveryGuidance))
                    Console.Error.WriteLine($"  Recovery: {result.RecoveryGuidance}");
            }
        }

        // Read-only advisory, outside the mutation try/catch and after every write for this assembly.
        // TryCollect never throws: a failure omits the notice and cannot change writes, success or exit code.
        result.PreservedLegacyValues = PluginLegacyPreservationService.TryCollect(legacyInputs, out var advisoryFailure);
        if (advisoryFailure is not null && globalOptions.Debug && !globalOptions.IsJsonMode)
            Console.Error.WriteLine($"  [debug] Preserved-value notice omitted: {advisoryFailure.GetType().Name}");

        foreach (var outcome in calls.Outcomes)
            if (!result.Outcomes.Any(o => o.EventId == outcome.EventId)) result.Outcomes.Add(outcome);
        result.Status = result.Success ? "completed" : "failed";
        return result;
    }

    /// <summary>
    /// Text-mode reasons for a version 2.0 verification that is not a match: what drifted (property names only,
    /// never expected or stored values) and every unsupported/unverifiable coverage item, then a pointer to diff.
    /// </summary>
    internal static IEnumerable<string> DescribeVerificationGaps(PluginDiffResult verification, string configFileName)
    {
        if (verification.Status == "match") yield break;
        foreach (var assembly in verification.Assemblies)
        {
            yield return $"  Assembly: {assembly.AssemblyName}";
            if (assembly.AssemblyMissing) yield return "    [MISSING] Assembly not registered in environment";
            foreach (var item in assembly.MissingSteps) yield return $"    [+] Missing step: {item.StepName}";
            foreach (var item in assembly.OrphanedSteps) yield return $"    [-] Orphaned step: {item.StepName}";
            foreach (var item in assembly.ModifiedSteps)
                yield return $"    [~] Modified step: {item.StepName} ({string.Join(", ", item.Changes.Select(c => c.Property))})";
            foreach (var item in assembly.MissingImages) yield return $"    [+] Missing image: {item.ImageName} on step {item.StepName}";
            foreach (var item in assembly.OrphanedImages) yield return $"    [-] Orphaned image: {item.ImageName} on step {item.StepName}";
            foreach (var item in assembly.ModifiedImages)
                yield return $"    [~] Modified image: {item.ImageName} on step {item.StepName} ({string.Join(", ", item.Changes.Select(c => c.Property))})";
            foreach (var item in assembly.Coverage.Unsupported) yield return $"    Unknown: {item.Path}: {item.Field}";
        }
        foreach (var item in verification.Coverage.Unsupported) yield return $"  Unknown: {item.Path}: {item.Field}";
        yield return $"  Run 'ppds plugins diff --config {configFileName}' for the full comparison, including expected and stored values.";
    }

    private static void WriteRetainedOutcomes(IReadOnlyList<DeploymentResult> results)
    {
        if (results.All(r => r.DryRun)) return;
        Console.Error.WriteLine("Retained deployment effects (no rollback was attempted):");
        foreach (var result in results)
        {
            Console.Error.WriteLine($"  {result.AssemblyName}: {result.Status}; steps {result.StepsCreated} created, {result.StepsUpdated} updated, {result.StepsDeleted} deleted; images {result.ImagesCreated} created, {result.ImagesUpdated} updated, {result.ImagesDeleted} deleted.");
            foreach (var outcome in result.Outcomes)
                Console.Error.WriteLine($"    {outcome.Scope}/{outcome.Phase}: {outcome.Entity} {outcome.Operation} {outcome.RecordId} — {outcome.Outcome}");
        }
        Console.Error.WriteLine($"  Coverage: {results[0].OutcomeCoverage}");
    }
    internal static DeploymentResult? GetInterruptedResult(Exception exception) => exception.Data[InterruptedResultKey] as DeploymentResult;

    private static void AttachImageCleanup(DeploymentResult result, PluginImagePruningResult cleanup)
    {
        var scoped = cleanup.ForAssembly(result.AssemblyName);
        result.ImageCleanup = scoped;
        result.ImagesDeleted = scoped.ImagesDeleted;
        foreach (var outcome in scoped.Outcomes)
            if (!result.Outcomes.Any(o => o.EventId == outcome.EventId)) result.Outcomes.Add(outcome);
        if (!scoped.Success)
        {
            result.Success = false;
            result.Status = scoped.Status;
        }
    }

    private static void RetainFailedOutcomes(DeploymentResult result, PluginMutationJournal calls, Exception exception)
    {
        result.Success = false;
        result.Status = "failed";
        calls.Attach(exception);
        foreach (var outcome in PluginMutationJournal.Read(exception))
        {
            if (result.Outcomes.Any(o => o.EventId == outcome.EventId)) continue;
            result.Outcomes.Add(outcome);
            if (outcome.Scope != "mutation" || outcome.Outcome != "acknowledged" || outcome.Phase != "row") continue;
            if (outcome.Entity == "sdkmessageprocessingstep")
            {
                if (outcome.Operation == "create") result.StepsCreated++;
                if (outcome.Operation == "update") result.StepsUpdated++;
            }
            if (outcome.Entity == "sdkmessageprocessingstepimage")
            {
                if (outcome.Operation == "create") result.ImagesCreated++;
                if (outcome.Operation == "update") result.ImagesUpdated++;
            }
        }
    }

    /// <summary>
    /// Returns only the Custom APIs owned by assemblies whose deployment completed successfully.
    /// The lists are positional because <see cref="ExecuteAsync"/> records one result for each
    /// configured assembly in order.
    /// </summary>
    internal static IReadOnlyList<(CustomApiConfig Api, Guid? AssemblyId)> SelectAssemblyCustomApisForDeployment(
        IReadOnlyList<PluginAssemblyConfig>? assemblies,
        IReadOnlyList<DeploymentResult> results)
    {
        if (assemblies == null || assemblies.Count == 0)
            return [];

        if (assemblies.Count != results.Count)
        {
            throw new ArgumentException(
                "Assembly deployment results must align with the configured assemblies.",
                nameof(results));
        }

        var selected = new List<(CustomApiConfig Api, Guid? AssemblyId)>();
        foreach (var (assembly, result) in assemblies.Zip(results))
        {
            if (!result.Success || assembly.CustomApis is not { Count: > 0 } apis)
                continue;
            var owner = result.TargetIdentity ?? throw new InvalidOperationException("A deployed Custom API requires its assembly ID.");
            foreach (var api in apis)
                selected.Add((api, owner.AssemblyId));
        }
        return selected;
    }

    /// <summary>The plug-in types this deployment registers, so a preview does not look for them in Dataverse.</summary>
    private static HashSet<string> DeployedTypeNames(
        IReadOnlyList<PluginAssemblyConfig> assemblies, IReadOnlyList<DeploymentResult> results)
        => assemblies.Zip(results)
            .Where(pair => pair.Second.Success)
            .SelectMany(pair => pair.First.Types.Select(type => type.TypeName)
                // Dataverse registers every plug-in type of a package itself.
                .Concat(string.Equals(pair.First.Type, "Nuget", StringComparison.OrdinalIgnoreCase) ? pair.First.AllTypeNames : []))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Plans the file's Custom APIs before the first write. A root-level Custom API needs a plug-in type that is
    /// registered or that this deployment registers first; a nested one gets its type from its own assembly later.
    /// A single assembly's allTypeNames are not registered. Dataverse registers a package's types itself, also those
    /// the file does not list, so with a package only the later check applies to a type the file does not name.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<CustomApiConfig, CustomApiDeploymentPlan>> PlanCustomApisAsync(
        IPluginRegistrationService registrationService, ICustomApiService customApiService,
        PluginRegistrationConfig config, CancellationToken cancellationToken)
    {
        if (CustomApiDeploymentPlanner.FindRepeated(config) is { Count: > 0 } repeated)
            throw new PpdsException(ErrorCodes.CustomApi.ValidationFailed,
                $"{string.Join(" ", repeated.Select(api => api.Describe()))} Nothing was deployed.");
        var assemblies = config.Assemblies ?? [];
        var packages = assemblies.Where(a => string.Equals(a.Type, "Nuget", StringComparison.OrdinalIgnoreCase)).ToList();
        var registeredFirst = assemblies.SelectMany(a => a.Types.Select(t => t.TypeName))
            .Concat(packages.SelectMany(p => p.AllTypeNames)).ToHashSet(StringComparer.Ordinal);
        var onlyListed = assemblies.Except(packages).SelectMany(a => a.AllTypeNames).ToHashSet(StringComparer.Ordinal);
        foreach (var api in config.CustomApis ?? [])
            if (!registeredFirst.Contains(api.PluginTypeName) &&
                (packages.Count == 0 || onlyListed.Contains(api.PluginTypeName)) &&
                await registrationService.GetPluginTypeByNameAsync(api.PluginTypeName, cancellationToken) is null)
                throw PluginTypeNotRegistered(api);
        return await CustomApiDeploymentPlanner.PlanAsync(customApiService,
            [.. config.CustomApis ?? [], .. assemblies.SelectMany(a => a.CustomApis ?? [])], cancellationToken);
    }

    private static PpdsException PluginTypeNotRegistered(CustomApiConfig api) => new(ErrorCodes.CustomApi.PluginTypeNotFound,
        $"Custom API '{api.UniqueName}' was not deployed: plugin type '{api.PluginTypeName}' is not registered.");

    private static async Task DeployCustomApisAsync(
        IPluginRegistrationService registrationService,
        ICustomApiService customApiService,
        List<(CustomApiConfig Api, Guid? AssemblyId)> customApis,
        IReadOnlyDictionary<CustomApiConfig, CustomApiDeploymentPlan> plans,
        Func<CustomApiConfig, string?> solutionOf,
        IReadOnlyList<DeploymentResult> results,
        IReadOnlySet<Guid> singleAssemblyIds,
        IReadOnlySet<string> deployedTypeNames,
        bool dryRun,
        GlobalOptionValues globalOptions,
        CancellationToken cancellationToken)
    {
        if (!globalOptions.IsJsonMode)
            Console.Error.WriteLine($"Deploying {customApis.Count} custom API(s)...");

        foreach (var (apiConfig, assemblyId) in customApis)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Look up the plugin type by fully qualified name. A Custom API nested under an assembly
            // looks only in that assembly, so a type name shared with another assembly (or another
            // version) does not make it ambiguous; a root-level Custom API searches every assembly
            // and is refused when the name matches more than one type (GH #2018).
            var pluginType = assemblyId is Guid owningAssembly
                ? await registrationService.GetPluginTypeByNameAsync(apiConfig.PluginTypeName, owningAssembly, cancellationToken)
                : await registrationService.GetPluginTypeByNameAsync(apiConfig.PluginTypeName, cancellationToken);

            // A type that only handles a Custom API has no step, so nothing above registered it. When this
            // deployment uploaded its assembly, the type is registered here; otherwise it must exist already.
            var canRegisterType = assemblyId is Guid owner && singleAssemblyIds.Contains(owner);
            if (pluginType is null && !canRegisterType && !(dryRun && deployedTypeNames.Contains(apiConfig.PluginTypeName)))
                throw PluginTypeNotRegistered(apiConfig);

            var plan = plans[apiConfig];
            foreach (var warning in plan.Warnings)
            {
                // JSON output has a place for warnings per assembly only; a root-level one goes to stderr.
                var assemblyResult = results.FirstOrDefault(r => assemblyId is not null && r.TargetIdentity?.AssemblyId == assemblyId);
                assemblyResult?.Warnings.Add(warning);
                if (assemblyResult is null || !globalOptions.IsJsonMode)
                    Console.Error.WriteLine($"  [!] Warning: {warning}");
            }
            var typeChanged = pluginType is null || pluginType.Id != plan.Existing?.PluginTypeId;

            if (dryRun)
            {
                if (!globalOptions.IsJsonMode)
                    Console.Error.WriteLine(plan.Existing is null ? $"  [Dry-Run] Would register custom API: {apiConfig.UniqueName}"
                        : plan.HasChanges || typeChanged ? $"  [Dry-Run] Would update custom API: {apiConfig.UniqueName}"
                        : $"  Custom API unchanged: {apiConfig.UniqueName}");
                continue;
            }

            var pluginTypeId = pluginType?.Id ?? await registrationService.UpsertPluginTypeAsync(
                assemblyId!.Value, apiConfig.PluginTypeName, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (plan.Existing is not { } existing)
            {
                var apiId = await customApiService.RegisterAsync(plan.Registration with { PluginTypeId = pluginTypeId }, cancellationToken: cancellationToken);
                await AddToSolutionAsync(apiId);
                if (!globalOptions.IsJsonMode)
                    Console.Error.WriteLine($"  Custom API registered: {apiConfig.UniqueName} ({apiId})");
                continue;
            }

            var update = plan.Update with { PluginTypeId = typeChanged ? pluginTypeId : null };
            if (update != new CustomApiUpdateRequest())
                await customApiService.UpdateAsync(existing.Id, update, cancellationToken);
            foreach (var (parameterId, request) in plan.ParameterUpdates)
                await customApiService.UpdateParameterAsync(parameterId, request, cancellationToken);
            foreach (var parameter in plan.NewParameters)
                await customApiService.AddParameterAsync(existing.Id, parameter, cancellationToken);
            await AddToSolutionAsync(existing.Id);
            if (!globalOptions.IsJsonMode)
                Console.Error.WriteLine($"  Custom API {(plan.HasChanges || typeChanged ? "updated" : "unchanged")}: {apiConfig.UniqueName}");

            // Also when nothing changed: an earlier deployment may have left it out (GH #2361).
            async Task AddToSolutionAsync(Guid id)
            {
                if (solutionOf(apiConfig) is { Length: > 0 } solution)
                    await customApiService.AddToSolutionAsync(id, solution, cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static string? ResolveAssemblyPath(PluginAssemblyConfig config, string configDir)
    {
        if (config.Type == "Nuget" && !string.IsNullOrEmpty(config.PackagePath))
        {
            return Path.GetFullPath(Path.Combine(configDir, config.PackagePath));
        }

        if (!string.IsNullOrEmpty(config.Path))
        {
            return Path.GetFullPath(Path.Combine(configDir, config.Path));
        }

        return null;
    }

    #region Result Models

    internal sealed record AssemblyDeploymentPreflight(
        PluginAssemblyConfig Assembly,
        string AssemblyPath,
        byte[] ArtifactBytes,
        string? PackageName = null,
        string? PackageAssemblyName = null,
        PluginPackageResolution? PackageResolution = null);

    internal sealed class DeploymentResult
    {
        internal PluginAssemblyIdentity? TargetIdentity { get; set; }
        internal PluginPackageResolution? PackageResolution { get; set; }

        [JsonPropertyName("imageCleanup")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PluginImagePruningResult? ImageCleanup { get; set; }

        [JsonPropertyName("assemblyName")]
        public string AssemblyName { get; set; } = string.Empty;

        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }

        [JsonPropertyName("errorCode")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("recoveryGuidance")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RecoveryGuidance { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "completed";

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("reconciliationStatus")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReconciliationStatus { get; set; }

        [JsonPropertyName("reconciliationPlan")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<PluginRegistrationFieldPlan>? ReconciliationPlan { get; set; }

        [JsonPropertyName("verification")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AssemblyDrift? Verification { get; set; }

        [JsonPropertyName("verificationScope")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ComparisonCoverage? VerificationScope { get; set; }

        /// <summary>
        /// Legacy (missing/1.0) files only: omitted optional values this deployment preserved that
        /// differ from what registration version 2.0 would write. Advisory; does not affect success.
        /// </summary>
        [JsonPropertyName("preservedLegacyValues")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<PreservedLegacyValue>? PreservedLegacyValues { get; set; }

        [JsonPropertyName("partial")]
        public bool Partial => !DryRun && !Success && (Outcomes.Any(o => o.Outcome == "acknowledged") || StepsCreated + StepsUpdated + StepsDeleted + ImagesCreated + ImagesUpdated + ImagesDeleted > 0);

        [JsonPropertyName("outcomes")]
        public List<PluginMutationOutcome> Outcomes { get; } = [];

        [JsonPropertyName("outcomeCoverage")]
        public string OutcomeCoverage => "Call-level registration outcomes; detailed step/image rows, secure configuration, solution and state phases when an upsert fails. Other internal suboperations and Custom APIs are not individually journaled.";

        [JsonPropertyName("stepsCreated")]
        public int StepsCreated { get; set; }

        [JsonPropertyName("stepsUpdated")]
        public int StepsUpdated { get; set; }

        [JsonPropertyName("stepsDeleted")]
        public int StepsDeleted { get; set; }

        [JsonPropertyName("imagesCreated")]
        public int ImagesCreated { get; set; }

        [JsonPropertyName("imagesUpdated")]
        public int ImagesUpdated { get; set; }

        [JsonPropertyName("imagesDeleted")]
        public int ImagesDeleted { get; set; }

        /// <summary>
        /// Advisory messages (e.g., residual functional-identity collisions). Deployment still
        /// proceeds; these surface ambiguity for the operator to resolve.
        /// </summary>
        [JsonPropertyName("warnings")]
        public List<string> Warnings { get; set; } = [];
    }

    /// <summary>
    /// Reference-identity comparer for mapping a specific <see cref="PluginStepConfig"/> instance to its
    /// matched environment step. Two distinct config objects with identical values must remain distinct
    /// keys (the matcher already zipped them positionally), so value equality would be wrong here.
    /// </summary>
    private sealed class StepConfigReferenceComparer : IEqualityComparer<PluginStepConfig>
    {
        public static readonly StepConfigReferenceComparer Instance = new();

        public bool Equals(PluginStepConfig? x, PluginStepConfig? y) => ReferenceEquals(x, y);

        public int GetHashCode(PluginStepConfig obj) =>
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    #endregion
}
