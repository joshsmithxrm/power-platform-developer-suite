using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using PPDS.Plugins;

namespace PPDS.Cli.Plugins.Extraction;

/// <summary>
/// Extracts plugin registration information from assemblies using MetadataLoadContext.
/// </summary>
public sealed class AssemblyExtractor : IDisposable
{
    private const string DataversePluginInterfaceName = "Microsoft.Xrm.Sdk.IPlugin";
    private const string DataverseSdkAssemblyName = "Microsoft.Xrm.Sdk";
    private static readonly Version DataverseSdkAssemblyVersion = new(9, 0, 0, 0);
    private static readonly ImmutableArray<byte> DataverseSdkPublicKeyToken =
        [0x31, 0xbf, 0x38, 0x56, 0xad, 0x36, 0x4e, 0x35];
    private static readonly Version NetFrameworkCoreAssemblyVersion = new(4, 0, 0, 0);
    private static readonly ImmutableArray<byte> NetFrameworkCorePublicKeyToken =
        [0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89];
    private const string PpdsPluginsAssemblyName = "PPDS.Plugins";
    private const string PluginStepAttributeName = "PPDS.Plugins.PluginStepAttribute";
    private const string PluginImageAttributeName = "PPDS.Plugins.PluginImageAttribute";
    private const string CustomApiAttributeName = "PPDS.Plugins.CustomApiAttribute";
    private const string CustomApiParameterAttributeName = "PPDS.Plugins.CustomApiParameterAttribute";
    private static readonly ImmutableArray<byte> PpdsPluginsPublicKeyToken =
        [0x0b, 0x08, 0x09, 0xfa, 0xff, 0x13, 0x57, 0x78];

    private static readonly ImmutableArray<byte> LegacyPpdsPluginsPublicKeyToken =
        [0x87, 0xa4, 0xb0, 0xda, 0xc5, 0x93, 0x74, 0xc6];

    /// <summary>
    /// Logical name of the embedded resource holding the zipped .NET Framework 4.6.2
    /// reference assemblies. Must stay in sync with the <c>EmbedNet462ReferenceAssemblies</c>
    /// target in <c>PPDS.Cli.csproj</c>.
    /// </summary>
    private const string Net462ResourceName = "PPDS.Cli.Resources.Net462ReferenceAssemblies.zip";

    /// <summary>
    /// Zero-byte marker written into the cache directory as the very last extraction step.
    /// Its presence proves extraction finished, but reuse also requires every file from the
    /// embedded ZIP to be present at its expected length. See #1326 and #1358.
    /// </summary>
    internal const string CompletionSentinelFileName = ".complete";

    /// <summary>
    /// Directory of embedded .NET Framework 4.6.2 reference assemblies, extracted once per
    /// process on first use. Null when the embedded resource is unavailable or extraction
    /// failed — in which case the resolver falls back to runtime-directory seeding.
    /// </summary>
    private static readonly Lazy<string?> Net462ReferenceDirectory =
        new(GetNet462ReferenceAssemblyDirectory);

    private readonly MetadataLoadContext _metadataLoadContext;
    private readonly string _assemblyPath;
    private readonly IReadOnlyList<string> _resolverPaths;
    private bool _disposed;

    private AssemblyExtractor(
        MetadataLoadContext metadataLoadContext,
        string assemblyPath,
        IReadOnlyList<string> resolverPaths)
    {
        _metadataLoadContext = metadataLoadContext;
        _assemblyPath = assemblyPath;
        _resolverPaths = resolverPaths;
    }

    /// <summary>
    /// Creates an extractor for the specified assembly.
    /// </summary>
    /// <param name="assemblyPath">Path to the assembly DLL.</param>
    /// <param name="referenceDirs">
    /// Optional additional directories to search for referenced assemblies, seeded ahead of the
    /// embedded reference assemblies and the process runtime directory. Supplied via the
    /// <c>--reference-dir</c> option for plugins whose dependencies live outside the target
    /// assembly's own directory.
    /// </param>
    /// <returns>An extractor instance that must be disposed.</returns>
    public static AssemblyExtractor Create(string assemblyPath, IReadOnlyList<string>? referenceDirs = null)
        => Create(assemblyPath, referenceDirs, includeRuntimeDirectory: true);

    /// <summary>
    /// Internal factory that allows suppressing runtime-directory seeding so tests can
    /// reproduce the single-file packaging environment — where no loose BCL DLLs exist on
    /// disk — and prove the embedded reference assemblies alone are sufficient. See #1294.
    /// </summary>
    internal static AssemblyExtractor Create(
        string assemblyPath,
        IReadOnlyList<string>? referenceDirs,
        bool includeRuntimeDirectory)
    {
        var assemblyPaths = BuildResolverPaths(assemblyPath, referenceDirs, includeRuntimeDirectory);
        var resolver = new PathAssemblyResolver(assemblyPaths);

        // Leave coreAssemblyName null: MetadataLoadContext infers the core assembly from the
        // target assembly's own references. Dataverse plugin assemblies target .NET Framework
        // 4.6.2, so the core resolves to mscorlib — which BuildResolverPaths seeds from the
        // embedded reference assemblies, ordered ahead of the runtime directory so it is found
        // even in a single-file publish (where no loose BCL DLLs exist on disk). Forcing an
        // explicit "mscorlib" would over-constrain the core for any non-net462 input, so null
        // is the more general choice — MLC binds whatever core the target actually references.
        var mlc = new MetadataLoadContext(resolver);

        return new AssemblyExtractor(mlc, assemblyPath, assemblyPaths);
    }

    /// <summary>
    /// Builds the ordered, de-duplicated list of assembly paths used to seed the
    /// <see cref="PathAssemblyResolver"/>. Ordering encodes priority (earlier wins):
    /// <list type="number">
    /// <item>the target assembly's own directory — user-local assemblies win;</item>
    /// <item>caller-supplied <paramref name="referenceDirs"/> (<c>--reference-dir</c>);</item>
    /// <item>the framework reference sets, in an order chosen from the target's core reference
    /// (see <see cref="TargetsModernDotNet"/>):
    /// <list type="bullet">
    /// <item>.NET Framework, .NET Standard or undetermined targets (the Dataverse plug-in case):
    /// the embedded .NET Framework 4.6.2 reference assemblies first (fixes single-file
    /// packaging, where no loose BCL DLLs exist on disk — #1294), then the process runtime
    /// directory, which can then supply only names the embedded set lacks;</item>
    /// <item>modern .NET targets (.NET Core 2.0 or later, .NET 5 or later): the process runtime
    /// directory first, so BCL names such as <c>System.Runtime</c> bind to the runtime's
    /// assemblies and post-4.6.2 API surface resolves (#1331), then the embedded reference
    /// assemblies as the fallback for single-file publishes, whose runtime directory holds
    /// no loose BCL DLLs.</item>
    /// </list></item>
    /// </list>
    /// De-duping by simple assembly name (keeping the first occurrence) preserves that priority
    /// and keeps resolution deterministic. <see cref="PathAssemblyResolver"/> tolerates
    /// duplicate simple names, but de-duping guarantees the ordering above wins.
    /// </summary>
    internal static List<string> BuildResolverPaths(
        string assemblyPath,
        IReadOnlyList<string>? referenceDirs,
        bool includeRuntimeDirectory)
    {
        var candidates = new List<string>();

        // 1. Target assembly's own directory.
        var directory = Path.GetDirectoryName(assemblyPath);
        if (string.IsNullOrEmpty(directory))
            directory = ".";
        candidates.AddRange(Directory.GetFiles(directory, "*.dll"));

        // 2. Caller-supplied reference directories.
        if (referenceDirs != null)
        {
            foreach (var dir in referenceDirs)
            {
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    candidates.AddRange(Directory.GetFiles(dir, "*.dll"));
            }
        }

        // 3 and 4. Framework reference sets: the embedded .NET Framework 4.6.2 reference
        // assemblies and the process runtime directory (empty of loose DLLs in single-file
        // publishes). A modern .NET target takes the runtime directory first (#1331).
        var runtimeFirst = includeRuntimeDirectory && TargetsModernDotNet(assemblyPath);
        if (runtimeFirst)
            AddRuntimeDirectory(candidates);

        var net462Dir = Net462ReferenceDirectory.Value;
        if (net462Dir != null)
            candidates.AddRange(Directory.GetFiles(net462Dir, "*.dll"));

        if (includeRuntimeDirectory && !runtimeFirst)
            AddRuntimeDirectory(candidates);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(candidates.Count);
        foreach (var path in candidates)
        {
            if (seen.Add(Path.GetFileNameWithoutExtension(path)))
                result.Add(path);
        }

        return result;
    }

    private static void AddRuntimeDirectory(List<string> candidates)
    {
        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        if (!string.IsNullOrEmpty(runtimeDir) && Directory.Exists(runtimeDir))
            candidates.AddRange(Directory.GetFiles(runtimeDir, "*.dll"));
    }

    /// <summary>
    /// First version of <c>System.Runtime</c> referenced by modern .NET (.NET Core 2.0). The
    /// .NET Framework and .NET Standard 1.x reference <c>System.Runtime</c> 4.0 or 4.1, which
    /// the embedded 4.6.2 facades serve.
    /// </summary>
    private static readonly Version ModernSystemRuntimeVersion = new(4, 2, 0, 0);

    /// <summary>
    /// Returns whether the assembly targets modern .NET (.NET Core 2.0 or later, .NET 5 or
    /// later), judged from its core references rather than its
    /// <c>TargetFrameworkAttribute</c>, which compilers do not always emit: no reference to
    /// <c>mscorlib</c>, and a reference to <c>System.Private.CoreLib</c> or to
    /// <c>System.Runtime</c> 4.2 or later. Returns <c>false</c> for .NET Framework, .NET
    /// Standard and anything unreadable, which keeps the embedded reference assemblies first;
    /// an unreadable file fails later with the extractor's own error.
    /// </summary>
    internal static bool TargetsModernDotNet(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
                return false;

            var reader = peReader.GetMetadataReader();
            var modern = false;
            foreach (var handle in reader.AssemblyReferences)
            {
                var reference = reader.GetAssemblyReference(handle);
                if (reader.StringComparer.Equals(reference.Name, "mscorlib", ignoreCase: true))
                    return false;

                if (reader.StringComparer.Equals(reference.Name, "System.Private.CoreLib", ignoreCase: true)
                    || (reader.StringComparer.Equals(reference.Name, "System.Runtime", ignoreCase: true)
                        && reference.Version >= ModernSystemRuntimeVersion))
                {
                    modern = true;
                }
            }

            return modern;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts the embedded .NET Framework 4.6.2 reference assemblies to a stable, content-
    /// addressed cache directory and returns its path, or <c>null</c> if the resource is
    /// unavailable or extraction fails. Never throws — callers fall back to runtime-directory
    /// seeding, so the fix can never make extraction worse than before. See #1294.
    /// </summary>
    internal static string? GetNet462ReferenceAssemblyDirectory()
        => GetNet462ReferenceAssemblyDirectory(cacheBaseDirOverride: null);

    /// <summary>
    /// Overload that redirects the cache base directory so tests can exercise cache
    /// corruption and self-healing against an isolated location instead of the real
    /// per-user application-data cache. The optional callback lets tests pause after a
    /// cache miss to reproduce a competing process publishing before recovery begins.
    /// </summary>
    internal static string? GetNet462ReferenceAssemblyDirectory(
        string? cacheBaseDirOverride, Action? cacheMissDetected = null)
    {
        try
        {
            var assembly = typeof(AssemblyExtractor).Assembly;
            using var resourceStream = assembly.GetManifestResourceStream(Net462ResourceName);
            if (resourceStream == null)
                return null;

            using var buffer = new MemoryStream();
            resourceStream.CopyTo(buffer);
            var zipBytes = buffer.ToArray();
            if (zipBytes.Length == 0)
                return null;

            // Content-addressed cache key: identical content reuses the cache, while a rebuilt
            // resource (new CLI version) lands in a fresh directory, so there is no stale cache.
            var hash = Convert.ToHexString(SHA256.HashData(zipBytes))[..16].ToLowerInvariant();

            // Never read or migrate the legacy shared-temp cache. Establish the account
            // boundary before the warm-cache fast path or any repair/cleanup (#1329).
            var baseDir = cacheBaseDirOverride == null
                ? ReferenceCacheDirectory.PrepareDefault()
                : ReferenceCacheDirectory.Prepare(cacheBaseDirOverride);
            var cacheDir = Path.Combine(baseDir, hash);
            ReferenceCacheDirectory.ValidateLock(cacheDir);
            using var zipStream = new MemoryStream(zipBytes, writable: false);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

            // Trust inspection must share the repair lock: a cooperating writer may
            // delete an incomplete tree between an attributes read and its ACL read.
            // Windows can report that transient deletion as access denied, not missing.
            // Validate the persistent lock before opening it; validate the cache only
            // after a writer has finished, without weakening any permission checks.
            using (AcquireReferenceCacheLock(cacheDir))
            {
                ReferenceCacheDirectory.ValidateCache(cacheDir);
                if (IsPopulated(cacheDir, archive))
                    return cacheDir;
            }

            // Keep the stale-miss seam outside the lock. Population rechecks the final
            // state under the same lock before deleting or replacing anything.
            cacheMissDetected?.Invoke();
            return PopulateReferenceCache(cacheDir, baseDir, archive);
        }
        catch (Exception ex)
        {
            // Never make things worse — fall back to runtime-directory seeding. But say so
            // (stderr — stdout is reserved for data): in a single-file install that fallback
            // has no loose BCL DLLs, so extraction will likely fail downstream with the
            // confusing "could not find core assembly" error. See #1326.
            Console.Error.WriteLine(
                "Warning: failed to extract embedded .NET Framework 4.6.2 reference assemblies; " +
                $"plugin extraction may fail for single-file installs: {ex.Message}");
            return null;
        }
    }

    private static string PopulateReferenceCache(string cacheDir, string baseDir, ZipArchive archive)
    {
        // Serialize repairs across processes, then revalidate under the lock. Otherwise a
        // caller acting on an earlier cache miss can delete a concurrent winner's complete
        // cache after that winner has already returned it to the metadata resolver.
        Directory.CreateDirectory(baseDir);
        using (AcquireReferenceCacheLock(cacheDir))
        {
            ReferenceCacheDirectory.ValidateCache(cacheDir);
            if (IsPopulated(cacheDir, archive))
                return cacheDir;

            // Self-heal: a cache directory that exists but fails validation is corrupt — e.g. a
            // temp cleaner deleted the sentinel or some DLLs but kept the directory. The cache key
            // is fixed per CLI version, so without deleting it here the corrupt directory would
            // never recover (and Directory.Move below would throw on the existing destination on
            // every run). See #1326.
            TryDeleteDirectory(cacheDir);

            // Extract to a unique staging directory, then atomically move it into place so a
            // concurrent extraction never observes a half-populated cache directory.
            var stagingDir = Path.Combine(baseDir, $".staging-{Guid.NewGuid():N}");
            ReferenceCacheDirectory.CreatePrivateDirectory(stagingDir);
            try
            {
                archive.ExtractToDirectory(stagingDir);

                // Completion sentinel, written only after every entry extracted: validation
                // treats any cache directory without it as incomplete.
                File.WriteAllBytes(Path.Combine(stagingDir, CompletionSentinelFileName), []);

                // A private staging root prevents traversal during extraction. Tighten only
                // newly extracted objects: a Unix default ACL or umask must not publish
                // group/other-writable files. Never change pre-existing cache permissions.
                if (!OperatingSystem.IsWindows())
                {
                    foreach (var path in Directory.EnumerateDirectories(stagingDir, "*", SearchOption.AllDirectories))
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    foreach (var path in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                ReferenceCacheDirectory.ValidateCache(stagingDir);

                if (IsPopulated(cacheDir, archive))
                    return cacheDir; // Another process won the race while we were extracting.

                Directory.CreateDirectory(Path.GetDirectoryName(cacheDir)!);
                try
                {
                    Directory.Move(stagingDir, cacheDir);
                }
                catch (IOException) when (IsPopulated(cacheDir, archive))
                {
                    // Race: another process created a complete cache between our check and move.
                    return cacheDir;
                }
                catch (IOException)
                {
                    // The destination exists but is invalid (e.g. re-created mid-run by a temp
                    // cleaner or a concurrent loser): delete it and retry the move once. If the
                    // retry loses to a concurrent winner, its cache is complete — use it.
                    TryDeleteDirectory(cacheDir);
                    try
                    {
                        Directory.Move(stagingDir, cacheDir);
                    }
                    catch (IOException) when (IsPopulated(cacheDir, archive))
                    {
                        return cacheDir;
                    }
                }

                return cacheDir;
            }
            finally
            {
                TryDeleteDirectory(stagingDir);
            }
        }
    }

    private static FileStream AcquireReferenceCacheLock(string cacheDir)
    {
        // Keep the lock file beside (not inside) the replaceable cache. Do not delete it on
        // close: waiters must all lock the same file, including across terminal sessions.
        // Its parent and any existing lock have already passed account-boundary checks.
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                return new FileStream(cacheDir + ".lock", options);
            }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// A cache directory is complete only when the sentinel and every file from the embedded
    /// ZIP are present at the expected length. The ZIP is the source of truth, so unrelated
    /// files cannot mask a missing facade and existing complete caches need no migration.
    /// This detects deletion/truncation; ReferenceCacheDirectory establishes the separate
    /// account boundary before this completeness check reads cached contents (#1329).
    /// </summary>
    internal static bool IsPopulated(string directory, ZipArchive archive)
    {
        if (!File.Exists(Path.Combine(directory, CompletionSentinelFileName)))
            return false;

        var cacheRoot = Path.GetFullPath(directory);
        if (!Path.EndsInDirectorySeparator(cacheRoot))
            cacheRoot += Path.DirectorySeparatorChar;

        foreach (var entry in archive.Entries)
        {
            if (entry.Name.Length == 0)
                continue; // Directory entries do not contain reference assemblies.

            // The ZIP is embedded, but still constrain validation to the cache. Keep the
            // trailing separator so a sibling with the same name prefix cannot pass.
            var path = Path.GetFullPath(Path.Combine(cacheRoot, entry.FullName));
            if (!path.StartsWith(cacheRoot, StringComparison.Ordinal))
                return false;

            var file = new FileInfo(path);
            if (!file.Exists || file.Length != entry.Length)
                return false;
        }

        return true;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Best-effort cleanup; a leftover staging dir is harmless.
        }
    }

    /// <summary>
    /// Extracts plugin registration configuration from the assembly.
    /// </summary>
    /// <returns>Assembly configuration with all plugin types and steps.</returns>
    public PluginAssemblyConfig Extract()
    {
        var assembly = _metadataLoadContext.LoadFromAssemblyPath(_assemblyPath);
        var assemblyName = assembly.GetName();
        var trustedRegistrationAttributes = ReadTrustedRegistrationAttributes(_assemblyPath);
        var (runtimePluginTypeNames, _) = ReadRuntimePluginTypeNames(_assemblyPath, _resolverPaths);

        var invalidAnnotatedTypeName = trustedRegistrationAttributes
            .Select(attribute => attribute.TypeName)
            .Distinct(StringComparer.Ordinal)
            .FirstOrDefault(typeName => !runtimePluginTypeNames.Contains(typeName));
        if (invalidAnnotatedTypeName != null)
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"Type '{invalidAnnotatedTypeName}' uses official PPDS registration metadata but is not a " +
                "public, concrete, closed runtime Microsoft.Xrm.Sdk.IPlugin implementation with a supported " +
                "public instance constructor.");
        }

        var config = new PluginAssemblyConfig
        {
            Name = assemblyName.Name ?? Path.GetFileNameWithoutExtension(_assemblyPath),
            Type = "Assembly",
            Path = Path.GetFileName(_assemblyPath),
            AllTypeNames = [],
            Types = []
        };

        var customApis = new List<CustomApiConfig>();

        // Get all exported deployable types (public, concrete, and closed).
        foreach (var type in assembly.GetExportedTypes())
        {
            if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
                continue;

            var typeName = type.FullName ?? type.Name;

            // Runtime plugin types are part of the package identity even when they do not use
            // PPDS registration attributes. Read this from raw metadata rather than calling
            // Type.GetInterfaces(): a normal Dataverse package references Microsoft.Xrm.Sdk but
            // does not bundle it, and MetadataLoadContext cannot resolve that interface from a
            // self-contained single-file CLI. This keeps allTypeNames truthful without inventing
            // a PluginTypeConfig (and therefore without inventing a registration step).
            if (runtimePluginTypeNames.Contains(typeName))
            {
                config.AllTypeNames.Add(typeName);
                config.RuntimePluginTypeNames.Add(typeName);
            }

            var customApiAttr = GetCustomApiAttribute(type, trustedRegistrationAttributes);
            var stepAttributes = GetPluginStepAttributes(type, trustedRegistrationAttributes);
            // Extract Custom API if annotated
            if (customApiAttr != null)
            {
                var parameterAttributes = GetCustomApiParameterAttributes(
                    type,
                    trustedRegistrationAttributes);
                var apiConfig = MapCustomApiAttribute(customApiAttr, type, parameterAttributes);
                customApis.Add(apiConfig);
            }

            // Check if type has plugin step attributes
            if (stepAttributes.Count == 0)
                continue;

            // Track all plugin type names for orphan detection
            if (!config.AllTypeNames.Contains(typeName, StringComparer.Ordinal))
                config.AllTypeNames.Add(typeName);

            var pluginType = new PluginTypeConfig
            {
                TypeName = typeName,
                Steps = []
            };

            var imageAttributes = GetPluginImageAttributes(type, trustedRegistrationAttributes);

            foreach (var stepAttr in stepAttributes)
            {
                var step = MapStepAttribute(stepAttr, type);

                // Find images for this step
                var stepImages = imageAttributes
                    .Where(img => MatchesStep(img, stepAttr))
                    .Select(MapImageAttribute)
                    .ToList();

                step.Images = stepImages;
                pluginType.Steps.Add(step);
            }

            foreach (var image in imageAttributes.Where(img => !stepAttributes.Any(step => MatchesStep(img, step))))
            {
                config.ExtractionWarnings.Add(
                    $"image '{MapImageAttribute(image).Name}' of {typeName} was left out: no [PluginStep] of the class has " +
                    $"StepId '{GetStepId(image)}'. The two must be equal, including upper and lower case.");
            }

            config.Types.Add(pluginType);
        }

        if (customApis.Count > 0)
            config.CustomApis = customApis;

        return config;
    }

    /// <summary>
    /// Reads only the plug-in classes in an assembly, without its registration attributes, so the assembly
    /// that defines those attributes is not needed. Also returns the classes whose base class is in an
    /// assembly that was not found: it is not known whether they are plug-ins.
    /// </summary>
    internal static (HashSet<string> PluginTypeNames, List<string> UnclassifiedTypeNames) ReadPluginTypeNames(string assemblyPath)
        => ReadRuntimePluginTypeNames(assemblyPath, BuildResolverPaths(assemblyPath, referenceDirs: null, includeRuntimeDirectory: true));

    /// <summary>
    /// Reads public, concrete types that implement <c>Microsoft.Xrm.Sdk.IPlugin</c> directly or
    /// through resolvable base classes and derived interfaces. The SDK interface itself is matched
    /// by its stable v9 strong-name identity, so a normal Dataverse package does not need to bundle Microsoft.Xrm.Sdk.
    /// Other referenced types are resolved from the same ordered paths as MetadataLoadContext,
    /// including caller-supplied <c>--reference-dir</c> paths.
    /// </summary>
    private static (HashSet<string> PluginTypeNames, List<string> UnclassifiedTypeNames) ReadRuntimePluginTypeNames(
        string assemblyPath,
        IReadOnlyList<string> resolverPaths)
    {
        using var resolver = new MetadataTypeResolver(resolverPaths);
        var target = resolver.LoadAssembly(assemblyPath);
        var implementsPlugin = new Dictionary<ResolvedMetadataType, bool>();
        var unresolvedLineages = new List<UnresolvedMetadataTypeException>();

        bool ImplementsPlugin(
            ResolvedMetadataType type,
            HashSet<ResolvedMetadataType> visiting,
            string exportedTypeName)
        {
            if (implementsPlugin.TryGetValue(type, out var cached))
                return cached;

            if (!visiting.Add(type))
                return false;

            try
            {
                var definition = type.Assembly.Reader.GetTypeDefinition(type.Handle);

                // Interfaces can inherit IPlugin through other interfaces, including interfaces
                // declared in another assembly. Check the well-known SDK metadata name before
                // attempting resolution because Microsoft.Xrm.Sdk is intentionally not bundled.
                var interfaces = definition.GetInterfaceImplementations()
                    .Select(type.Assembly.Reader.GetInterfaceImplementation)
                    .ToList();
                if (interfaces.Any(implementation =>
                        IsDataversePluginInterfaceReference(
                            type.Assembly.Reader,
                            implementation.Interface)))
                {
                    implementsPlugin[type] = true;
                    return true;
                }

                var unresolvedBranches = new List<UnresolvedMetadataTypeException>();
                foreach (var implementation in interfaces)
                {
                    try
                    {
                        if (!resolver.TryResolve(type.Assembly, implementation.Interface, out var interfaceType))
                        {
                            throw resolver.CreateUnresolvedTypeException(
                                exportedTypeName,
                                type.Assembly,
                                implementation.Interface);
                        }

                        if (ImplementsPlugin(interfaceType, visiting, exportedTypeName))
                        {
                            implementsPlugin[type] = true;
                            return true;
                        }
                    }
                    catch (UnresolvedMetadataTypeException ex)
                    {
                        // A different interface or the base type may still prove this is an
                        // IPlugin. Defer the recovery error until every inheritance branch fails.
                        unresolvedBranches.Add(ex);
                    }
                }

                // No class in the official SDK implements IPlugin, so an early-bound class that
                // derives from Entity needs no lookup. The SDK is normally not in the package.
                if (!definition.BaseType.IsNil
                    && !IsDataverseSdkTypeReference(type.Assembly.Reader, definition.BaseType))
                {
                    try
                    {
                        if (!resolver.TryResolve(type.Assembly, definition.BaseType, out var baseType))
                        {
                            var unresolved = resolver.CreateUnresolvedTypeException(
                                exportedTypeName,
                                type.Assembly,
                                definition.BaseType);
                            unresolved.IsBaseClass = true;
                            throw unresolved;
                        }

                        if (ImplementsPlugin(baseType, visiting, exportedTypeName))
                        {
                            implementsPlugin[type] = true;
                            return true;
                        }
                    }
                    catch (UnresolvedMetadataTypeException ex)
                    {
                        unresolvedBranches.Add(ex);
                    }
                }

                if (unresolvedBranches.Count > 0)
                {
                    unresolvedBranches[0].IsBaseClass = unresolvedBranches.Exists(branch => branch.IsBaseClass);
                    throw unresolvedBranches[0];
                }

                implementsPlugin[type] = false;
                return false;
            }
            finally
            {
                visiting.Remove(type);
            }
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        var unclassified = new List<string>();
        foreach (var handle in target.Reader.TypeDefinitions)
        {
            var typeName = GetTypeDefinitionFullName(target.Reader, handle);

            if (!IsPublicConcreteClosedPluginClassDefinition(target.Reader, handle))
                continue;

            try
            {
                if (!ImplementsPlugin(new ResolvedMetadataType(target, handle), [], typeName))
                    continue;

                if (!HasSupportedDataversePluginConstructor(target.Reader, handle))
                {
                    throw new PpdsException(
                        ErrorCodes.Validation.InvalidValue,
                        $"Runtime plug-in type '{typeName}' does not expose a supported public instance " +
                        "constructor. Dataverse plug-ins must declare (), (string), or (string, string).");
                }

                result.Add(typeName);
            }
            catch (UnresolvedMetadataTypeException ex)
            {
                // An exported helper can implement an unrelated interface whose assembly is not
                // packaged (Microsoft.Xrm.Sdk.ITracingService is a common example). Keep that
                // lineage failure local to the type so a separately proven IPlugin still makes
                // the assembly a valid candidate. If no runtime plug-in can be proven, surface
                // the first unresolved lineage with its --reference-dir recovery guidance.
                unresolvedLineages.Add(ex);
                // An interface from elsewhere is common on a helper and says nothing about plug-ins.
                if (ex.IsBaseClass)
                    unclassified.Add(typeName);
            }
        }

        if (result.Count == 0 && unresolvedLineages.Count > 0)
            throw unresolvedLineages[0];

        return (result, unclassified);
    }

    internal static bool IsDeployablePluginTypeDefinition(
        MetadataReader reader,
        TypeDefinitionHandle handle)
        => IsPublicConcreteClosedPluginClassDefinition(reader, handle)
            && HasSupportedDataversePluginConstructor(reader, handle);

    private static bool IsPublicConcreteClosedPluginClassDefinition(
        MetadataReader reader,
        TypeDefinitionHandle handle)
    {
        var definition = reader.GetTypeDefinition(handle);
        return IsExported(reader, handle)
            && (definition.Attributes & TypeAttributes.Abstract) == 0
            && (definition.Attributes & TypeAttributes.Interface) == 0
            && definition.GetGenericParameters().Count == 0
            && !IsValueTypeDefinition(reader, definition);
    }

    private static bool HasSupportedDataversePluginConstructor(
        MetadataReader reader,
        TypeDefinitionHandle handle)
    {
        var definition = reader.GetTypeDefinition(handle);
        foreach (var methodHandle in definition.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (!reader.StringComparer.Equals(method.Name, ".ctor")
                || (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public
                || (method.Attributes & MethodAttributes.Static) != 0
                || (method.Attributes & MethodAttributes.SpecialName) == 0
                || (method.Attributes & MethodAttributes.RTSpecialName) == 0
                || method.GetGenericParameters().Count > 0)
            {
                continue;
            }

            var signature = method.DecodeSignature(ConstructorSignatureTypeProvider.Instance, genericContext: null);
            if (!signature.Header.IsInstance
                || signature.Header.CallingConvention != SignatureCallingConvention.Default
                || signature.ReturnType != ConstructorSignatureType.Void
                || signature.ParameterTypes.Length > 2
                || signature.ParameterTypes.Any(type => type != ConstructorSignatureType.String))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsValueTypeDefinition(MetadataReader reader, TypeDefinition definition)
    {
        if (definition.BaseType.Kind != HandleKind.TypeReference)
            return false;

        var baseHandle = (TypeReferenceHandle)definition.BaseType;
        var baseTypeName = GetTypeReferenceFullName(reader, baseHandle);
        if (baseTypeName is not ("System.ValueType" or "System.Enum"))
            return false;

        var reference = reader.GetTypeReference(baseHandle);
        return reference.ResolutionScope.Kind == HandleKind.AssemblyReference
            && IsNetFrameworkCoreAssemblyReference(
                reader,
                (AssemblyReferenceHandle)reference.ResolutionScope);
    }

    internal static bool IsNetFrameworkCoreAssemblyReference(
        MetadataReader reader,
        AssemblyReferenceHandle handle)
    {
        var reference = reader.GetAssemblyReference(handle);
        return reader.StringComparer.Equals(reference.Name, "mscorlib")
            && IsNetFrameworkAssemblyReference(reader, handle);
    }

    /// <summary>
    /// Returns whether a reference is to a library signed with the .NET Framework's own key
    /// (<c>mscorlib</c>, <c>System</c>, <c>System.Core</c> and the like). None of them can depend on
    /// <c>IPlugin</c>. The key is the test, not the name: a custom <c>System.*</c> library does not qualify.
    /// </summary>
    internal static bool IsNetFrameworkAssemblyReference(
        MetadataReader reader,
        AssemblyReferenceHandle handle)
    {
        var reference = reader.GetAssemblyReference(handle);
        return reference.Version == NetFrameworkCoreAssemblyVersion
            && string.IsNullOrEmpty(reader.GetString(reference.Culture))
            && (reference.Flags & AssemblyFlags.PublicKey) == 0
            && reader.GetBlobBytes(reference.PublicKeyOrToken)
                .AsSpan()
                .SequenceEqual(NetFrameworkCorePublicKeyToken.AsSpan());
    }

    private static bool IsExported(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var definition = reader.GetTypeDefinition(handle);
        var visibility = definition.Attributes & TypeAttributes.VisibilityMask;
        if (definition.GetDeclaringType().IsNil)
            return visibility == TypeAttributes.Public;

        return visibility == TypeAttributes.NestedPublic
            && IsExported(reader, definition.GetDeclaringType());
    }

    internal static bool IsDataversePluginInterfaceReference(
        MetadataReader reader,
        EntityHandle handle)
    {
        return IsDataverseSdkTypeReference(reader, handle)
            && GetTypeReferenceFullName(reader, (TypeReferenceHandle)handle) == DataversePluginInterfaceName;
    }

    /// <summary>
    /// Returns whether a handle refers directly to a type in the official strong-named
    /// <c>Microsoft.Xrm.Sdk</c> assembly. Used on a base type, this proves that the base is not a
    /// plug-in: no class in the SDK implements <c>IPlugin</c>. It proves nothing for an interface,
    /// because an SDK interface can extend <c>IPlugin</c>.
    /// </summary>
    internal static bool IsDataverseSdkTypeReference(
        MetadataReader reader,
        EntityHandle handle)
    {
        if (handle.Kind != HandleKind.TypeReference)
            return false;

        var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
            return false;

        var assemblyReference = reader.GetAssemblyReference(
            (AssemblyReferenceHandle)reference.ResolutionScope);
        if (!reader.StringComparer.Equals(assemblyReference.Name, DataverseSdkAssemblyName)
            || assemblyReference.Version != DataverseSdkAssemblyVersion
            || (assemblyReference.Flags & AssemblyFlags.PublicKey) != 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(reader.GetString(assemblyReference.Culture)))
            return false;

        var publicKeyToken = reader.GetBlobBytes(assemblyReference.PublicKeyOrToken);
        return publicKeyToken.AsSpan().SequenceEqual(DataverseSdkPublicKeyToken.AsSpan());
    }

    /// <summary>
    /// Returns whether a raw metadata custom attribute is a supported PPDS registration
    /// attribute referenced directly from the official strong-named PPDS.Plugins assembly.
    /// Local lookalikes, wrong-token assemblies, and forwarding shims do not qualify.
    /// </summary>
    internal static bool IsOfficialPpdsRegistrationAttribute(
        MetadataReader reader,
        CustomAttributeHandle handle)
    {
        var attributeType = GetAttributeType(reader, handle);
        if (attributeType.Kind != HandleKind.TypeReference)
            return false;

        var typeReferenceHandle = (TypeReferenceHandle)attributeType;
        var typeName = GetTypeReferenceFullName(reader, typeReferenceHandle);
        if (typeName is not PluginStepAttributeName and not CustomApiAttributeName)
        {
            return false;
        }

        return GetPpdsPluginsToken(reader, typeReferenceHandle).SequenceEqual(PpdsPluginsPublicKeyToken.AsSpan());
    }

    private static EntityHandle GetAttributeType(
        MetadataReader reader,
        CustomAttributeHandle handle)
    {
        var attribute = reader.GetCustomAttribute(handle);
        return attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference(
                (MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => reader.GetMethodDefinition(
                (MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
            _ => default
        };
    }

    private static ReadOnlySpan<byte> GetPpdsPluginsToken(
        MetadataReader reader,
        TypeReferenceHandle typeReferenceHandle)
    {
        var typeReference = reader.GetTypeReference(typeReferenceHandle);

        if (typeReference.ResolutionScope.Kind != HandleKind.AssemblyReference)
            return [];

        var assemblyReference = reader.GetAssemblyReference(
            (AssemblyReferenceHandle)typeReference.ResolutionScope);
        if (!reader.StringComparer.Equals(assemblyReference.Name, PpdsPluginsAssemblyName)
            || (assemblyReference.Flags & AssemblyFlags.PublicKey) != 0
            || !string.IsNullOrEmpty(reader.GetString(assemblyReference.Culture)))
        {
            return [];
        }

        return reader.GetBlobBytes(assemblyReference.PublicKeyOrToken);
    }

    /// <summary>
    /// Compares a metadata AssemblyRef with an assembly definition using the strong-binding
    /// identity fields. Version is matched exactly because no runtime binding redirects are
    /// available during static extraction.
    /// </summary>
    internal static bool AssemblyReferenceMatchesDefinition(
        MetadataReader referenceReader,
        AssemblyReferenceHandle referenceHandle,
        MetadataReader definitionReader)
    {
        if (!definitionReader.IsAssembly)
            return false;

        var reference = referenceReader.GetAssemblyReference(referenceHandle);
        var definition = definitionReader.GetAssemblyDefinition();
        if (!string.Equals(
                referenceReader.GetString(reference.Name),
                definitionReader.GetString(definition.Name),
                StringComparison.OrdinalIgnoreCase)
            || reference.Version != definition.Version
            || !string.Equals(
                referenceReader.GetString(reference.Culture),
                definitionReader.GetString(definition.Culture),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var referenceToken = GetPublicKeyToken(
            referenceReader.GetBlobBytes(reference.PublicKeyOrToken),
            (reference.Flags & AssemblyFlags.PublicKey) != 0);
        var definitionToken = GetPublicKeyToken(
            definitionReader.GetBlobBytes(definition.PublicKey),
            hasFullPublicKey: true);
        return referenceToken.AsSpan().SequenceEqual(definitionToken);
    }

    private static byte[] GetPublicKeyToken(byte[] keyOrToken, bool hasFullPublicKey)
    {
        if (!hasFullPublicKey || keyOrToken.Length == 0)
            return keyOrToken;

        var hash = SHA1.HashData(keyOrToken);
        var token = new byte[8];
        for (var index = 0; index < token.Length; index++)
            token[index] = hash[hash.Length - 1 - index];
        return token;
    }

    private static HashSet<RegistrationAttributeKey> ReadTrustedRegistrationAttributes(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata)
            return [];

        var reader = peReader.GetMetadataReader();
        var trust = new Dictionary<RegistrationAttributeKey, RegistrationAttributeTrust>();
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var typeName = GetTypeDefinitionFullName(reader, typeHandle);
            var definition = reader.GetTypeDefinition(typeHandle);
            foreach (var attributeHandle in definition.GetCustomAttributes())
            {
                var attributeType = GetAttributeType(reader, attributeHandle);
                var attributeName = GetPpdsAttributeName(reader, attributeType);
                if (attributeName == null)
                    continue;

                var token = attributeType.Kind == HandleKind.TypeReference
                    ? GetPpdsPluginsToken(reader, (TypeReferenceHandle)attributeType)
                    : default;
                if (token.SequenceEqual(LegacyPpdsPluginsPublicKeyToken.AsSpan()))
                {
                    var assemblyName = reader.GetString(reader.GetAssemblyDefinition().Name);
                    throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                        $"Assembly '{assemblyName}' uses a legacy PPDS registration attribute on '{typeName}'. " +
                        "Rebuild with PPDS.Plugins 3.0.0 or later.");
                }

                var key = new RegistrationAttributeKey(typeName, attributeName);
                trust.TryGetValue(key, out var state);
                if (token.SequenceEqual(PpdsPluginsPublicKeyToken.AsSpan()))
                    state = state with { HasOfficial = true };
                else
                    state = state with { HasUntrusted = true };
                trust[key] = state;
            }
        }

        return trust
            .Where(pair => pair.Value is { HasOfficial: true, HasUntrusted: false })
            .Select(pair => pair.Key)
            .ToHashSet();
    }

    private static string? GetPpdsAttributeName(
        MetadataReader reader,
        EntityHandle attributeType)
    {
        var typeName = attributeType.Kind switch
        {
            HandleKind.TypeReference => GetTypeReferenceFullName(
                reader,
                (TypeReferenceHandle)attributeType),
            HandleKind.TypeDefinition => GetTypeDefinitionFullName(
                reader,
                (TypeDefinitionHandle)attributeType),
            _ => null
        };

        return typeName is PluginStepAttributeName
            or PluginImageAttributeName
            or CustomApiAttributeName
            or CustomApiParameterAttributeName
            ? typeName
            : null;
    }

    private sealed class MetadataTypeResolver : IDisposable
    {
        private static readonly TypeSpecificationProvider TypeSpecificationDecoder = new();
        private readonly Dictionary<string, string> _pathsByAssemblyName =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MetadataAssembly> _assembliesByPath =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly IReadOnlyList<string> _resolverPaths;

        internal MetadataTypeResolver(IEnumerable<string> resolverPaths)
        {
            _resolverPaths = resolverPaths.ToList();
            foreach (var path in _resolverPaths)
            {
                // Assembly references conventionally match the DLL filename. Seed that cheap
                // lookup eagerly; if a dependency DLL was renamed, TryFindAssemblyPath falls
                // back to reading manifest identities lazily. This avoids opening unrelated
                // resolver files merely to inspect one inheritance chain.
                _pathsByAssemblyName.TryAdd(Path.GetFileNameWithoutExtension(path), path);
            }
        }

        internal MetadataAssembly LoadAssembly(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (_assembliesByPath.TryGetValue(fullPath, out var existing))
                return existing;

            var stream = File.OpenRead(fullPath);
            try
            {
                var peReader = new PEReader(stream);
                try
                {
                    if (!peReader.HasMetadata)
                    {
                        throw new BadImageFormatException($"Assembly '{path}' does not contain managed metadata.");
                    }

                    var reader = peReader.GetMetadataReader();
                    if (!reader.IsAssembly)
                    {
                        throw new BadImageFormatException($"File '{path}' is not a managed assembly manifest.");
                    }

                    var assemblyName = reader.GetString(reader.GetAssemblyDefinition().Name);
                    var assembly = new MetadataAssembly(stream, peReader, reader);
                    _assembliesByPath.Add(fullPath, assembly);
                    _pathsByAssemblyName.TryAdd(assemblyName, fullPath);
                    return assembly;
                }
                catch
                {
                    peReader.Dispose();
                    throw;
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal string? GetTypeFullName(MetadataAssembly assembly, EntityHandle handle)
        {
            return GetTypeFullName(assembly, handle, []);
        }

        private string? GetTypeFullName(
            MetadataAssembly assembly,
            EntityHandle handle,
            HashSet<MetadataEntityHandle> visiting)
        {
            var key = new MetadataEntityHandle(assembly, handle);
            if (!visiting.Add(key))
                return null;

            try
            {
                return handle.Kind switch
                {
                    HandleKind.TypeDefinition =>
                        GetTypeDefinitionFullName(assembly.Reader, (TypeDefinitionHandle)handle),
                    HandleKind.TypeReference =>
                        GetTypeReferenceFullName(assembly.Reader, (TypeReferenceHandle)handle),
                    HandleKind.TypeSpecification => GetTypeSpecificationFullName(
                        assembly,
                        (TypeSpecificationHandle)handle,
                        visiting),
                    _ => null
                };
            }
            finally
            {
                visiting.Remove(key);
            }
        }

        internal bool TryResolve(
            MetadataAssembly context,
            EntityHandle handle,
            out ResolvedMetadataType resolved)
        {
            return TryResolve(context, handle, [], out resolved);
        }

        private bool TryResolve(
            MetadataAssembly context,
            EntityHandle handle,
            HashSet<MetadataEntityHandle> visiting,
            out ResolvedMetadataType resolved)
        {
            var key = new MetadataEntityHandle(context, handle);
            if (!visiting.Add(key))
            {
                resolved = default;
                return false;
            }

            try
            {
                if (handle.Kind == HandleKind.TypeDefinition)
                {
                    resolved = new ResolvedMetadataType(context, (TypeDefinitionHandle)handle);
                    return true;
                }

                if (handle.Kind == HandleKind.TypeReference)
                {
                    return TryResolveTypeReference(
                        context,
                        (TypeReferenceHandle)handle,
                        visiting,
                        out resolved);
                }

                if (handle.Kind == HandleKind.TypeSpecification)
                {
                    if (!TryDecodeTypeSpecification(
                            context.Reader,
                            (TypeSpecificationHandle)handle,
                            out var genericType))
                    {
                        resolved = default;
                        return false;
                    }

                    return TryResolve(context, genericType, visiting, out resolved);
                }

                resolved = default;
                return false;
            }
            finally
            {
                visiting.Remove(key);
            }
        }

        private string? GetTypeSpecificationFullName(
            MetadataAssembly context,
            TypeSpecificationHandle handle,
            HashSet<MetadataEntityHandle> visiting)
        {
            return TryDecodeTypeSpecification(context.Reader, handle, out var genericType)
                ? GetTypeFullName(context, genericType, visiting)
                : null;
        }

        private static bool TryDecodeTypeSpecification(
            MetadataReader reader,
            TypeSpecificationHandle handle,
            out EntityHandle namedType)
        {
            try
            {
                namedType = reader.GetTypeSpecification(handle)
                    .DecodeSignature(TypeSpecificationDecoder, genericContext: null);
                return !namedType.IsNil;
            }
            catch (BadImageFormatException)
            {
                namedType = default;
                return false;
            }
        }

        private sealed class TypeSpecificationProvider :
            ISignatureTypeProvider<EntityHandle, object?>
        {
            public EntityHandle GetArrayType(EntityHandle elementType, ArrayShape shape) => default;

            public EntityHandle GetByReferenceType(EntityHandle elementType) => default;

            public EntityHandle GetFunctionPointerType(MethodSignature<EntityHandle> signature) => default;

            public EntityHandle GetGenericInstantiation(
                EntityHandle genericType,
                ImmutableArray<EntityHandle> typeArguments) => genericType;

            public EntityHandle GetGenericMethodParameter(object? genericContext, int index) => default;

            public EntityHandle GetGenericTypeParameter(object? genericContext, int index) => default;

            public EntityHandle GetModifiedType(
                EntityHandle modifier,
                EntityHandle unmodifiedType,
                bool isRequired) => unmodifiedType;

            public EntityHandle GetPinnedType(EntityHandle elementType) => default;

            public EntityHandle GetPointerType(EntityHandle elementType) => default;

            public EntityHandle GetPrimitiveType(PrimitiveTypeCode typeCode) => default;

            public EntityHandle GetSZArrayType(EntityHandle elementType) => default;

            public EntityHandle GetTypeFromDefinition(
                MetadataReader reader,
                TypeDefinitionHandle handle,
                byte rawTypeKind) => handle;

            public EntityHandle GetTypeFromReference(
                MetadataReader reader,
                TypeReferenceHandle handle,
                byte rawTypeKind) => handle;

            public EntityHandle GetTypeFromSpecification(
                MetadataReader reader,
                object? genericContext,
                TypeSpecificationHandle handle,
                byte rawTypeKind) => handle;
        }

        internal UnresolvedMetadataTypeException CreateUnresolvedTypeException(
            string exportedTypeName,
            MetadataAssembly context,
            EntityHandle handle)
        {
            var referencedType = GetTypeFullName(context, handle) ?? $"metadata handle {handle.Kind}";
            return new UnresolvedMetadataTypeException(
                $"Could not determine whether exported type '{exportedTypeName}' implements " +
                $"Microsoft.Xrm.Sdk.IPlugin because referenced type '{referencedType}' could not be resolved. " +
                "Pass the folder that holds the dependency with --reference-dir, usually the project's build output " +
                "folder, for example --reference-dir bin/Release/net462.");
        }

        private bool TryResolveTypeReference(
            MetadataAssembly context,
            TypeReferenceHandle handle,
            HashSet<MetadataEntityHandle> visiting,
            out ResolvedMetadataType resolved)
        {
            var reference = context.Reader.GetTypeReference(handle);
            var name = context.Reader.GetString(reference.Name);

            if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                if (!TryResolve(
                        context,
                        reference.ResolutionScope,
                        visiting,
                        out var declaringType))
                {
                    resolved = default;
                    return false;
                }

                var declaringDefinition = declaringType.Assembly.Reader.GetTypeDefinition(declaringType.Handle);
                foreach (var nestedHandle in declaringDefinition.GetNestedTypes())
                {
                    var nested = declaringType.Assembly.Reader.GetTypeDefinition(nestedHandle);
                    if (declaringType.Assembly.Reader.StringComparer.Equals(nested.Name, name))
                    {
                        resolved = new ResolvedMetadataType(declaringType.Assembly, nestedHandle);
                        return true;
                    }
                }

                resolved = default;
                return false;
            }

            MetadataAssembly targetAssembly;
            if (reference.ResolutionScope.Kind is HandleKind.ModuleDefinition or HandleKind.ModuleReference)
            {
                targetAssembly = context;
            }
            else if (reference.ResolutionScope.Kind == HandleKind.AssemblyReference)
            {
                if (!TryFindAssemblyPath(context.Reader, (AssemblyReferenceHandle)reference.ResolutionScope, out var path))
                {
                    resolved = default;
                    return false;
                }

                targetAssembly = LoadAssembly(path);
            }
            else
            {
                resolved = default;
                return false;
            }

            var @namespace = context.Reader.GetString(reference.Namespace);
            foreach (var candidateHandle in targetAssembly.Reader.TypeDefinitions)
            {
                var candidate = targetAssembly.Reader.GetTypeDefinition(candidateHandle);
                if (!candidate.GetDeclaringType().IsNil)
                    continue;

                if (targetAssembly.Reader.StringComparer.Equals(candidate.Name, name)
                    && targetAssembly.Reader.StringComparer.Equals(candidate.Namespace, @namespace))
                {
                    resolved = new ResolvedMetadataType(targetAssembly, candidateHandle);
                    return true;
                }
            }

            resolved = default;
            return false;
        }

        private bool TryFindAssemblyPath(
            MetadataReader referenceReader,
            AssemblyReferenceHandle referenceHandle,
            out string path)
        {
            var assemblyReference = referenceReader.GetAssemblyReference(referenceHandle);
            var assemblyName = referenceReader.GetString(assemblyReference.Name);
            if (_pathsByAssemblyName.TryGetValue(assemblyName, out path!))
            {
                if (AssemblyReferenceMatchesPath(referenceReader, referenceHandle, path))
                    return true;

                _pathsByAssemblyName.Remove(assemblyName);
            }

            // A dependency DLL can be renamed independently of its manifest identity. Only when
            // the filename convention fails do we inspect resolver manifests, tolerating native,
            // inaccessible, or resource-only DLLs that are unrelated to the required type.
            foreach (var candidate in _resolverPaths)
            {
                var actualName = TryReadAssemblySimpleName(candidate);
                if (!string.IsNullOrEmpty(actualName))
                    _pathsByAssemblyName.TryAdd(actualName, candidate);

                if (string.Equals(actualName, assemblyName, StringComparison.OrdinalIgnoreCase)
                    && AssemblyReferenceMatchesPath(referenceReader, referenceHandle, candidate))
                {
                    path = candidate;
                    return true;
                }
            }

            path = string.Empty;
            return false;
        }

        private static bool AssemblyReferenceMatchesPath(
            MetadataReader referenceReader,
            AssemblyReferenceHandle referenceHandle,
            string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var peReader = new PEReader(stream);
                return peReader.HasMetadata
                    && AssemblyReferenceMatchesDefinition(
                        referenceReader,
                        referenceHandle,
                        peReader.GetMetadataReader());
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static string? TryReadAssemblySimpleName(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var peReader = new PEReader(stream);
                if (!peReader.HasMetadata)
                    return null;

                var reader = peReader.GetMetadataReader();
                return reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : null;
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            foreach (var assembly in _assembliesByPath.Values)
                assembly.Dispose();
        }
    }

    private sealed class MetadataAssembly : IDisposable
    {
        private readonly Stream _stream;
        private readonly PEReader _peReader;

        internal MetadataAssembly(
            Stream stream,
            PEReader peReader,
            MetadataReader reader)
        {
            _stream = stream;
            _peReader = peReader;
            Reader = reader;
        }

        internal MetadataReader Reader { get; }

        public void Dispose()
        {
            _peReader.Dispose();
            _stream.Dispose();
        }
    }

    private readonly record struct ResolvedMetadataType(
        MetadataAssembly Assembly,
        TypeDefinitionHandle Handle);

    private readonly record struct MetadataEntityHandle(
        MetadataAssembly Assembly,
        EntityHandle Handle);

    private readonly record struct RegistrationAttributeKey(string TypeName, string AttributeName);

    private readonly record struct RegistrationAttributeTrust(bool HasOfficial, bool HasUntrusted);

    private enum ConstructorSignatureType
    {
        Other,
        Void,
        String
    }

    private sealed class ConstructorSignatureTypeProvider
        : ISignatureTypeProvider<ConstructorSignatureType, object?>
    {
        internal static ConstructorSignatureTypeProvider Instance { get; } = new();

        public ConstructorSignatureType GetArrayType(ConstructorSignatureType elementType, ArrayShape shape)
            => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetByReferenceType(ConstructorSignatureType elementType)
            => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetFunctionPointerType(
            MethodSignature<ConstructorSignatureType> signature) => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetGenericInstantiation(
            ConstructorSignatureType genericType,
            ImmutableArray<ConstructorSignatureType> typeArguments) => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetGenericMethodParameter(object? genericContext, int index)
            => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetGenericTypeParameter(object? genericContext, int index)
            => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetModifiedType(
            ConstructorSignatureType modifier,
            ConstructorSignatureType unmodifiedType,
            bool isRequired) => unmodifiedType;

        public ConstructorSignatureType GetPinnedType(ConstructorSignatureType elementType) => elementType;

        public ConstructorSignatureType GetPointerType(ConstructorSignatureType elementType)
            => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetPrimitiveType(PrimitiveTypeCode typeCode)
            => typeCode switch
            {
                PrimitiveTypeCode.Void => ConstructorSignatureType.Void,
                PrimitiveTypeCode.String => ConstructorSignatureType.String,
                _ => ConstructorSignatureType.Other
            };

        public ConstructorSignatureType GetSZArrayType(ConstructorSignatureType elementType)
            => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetTypeFromDefinition(
            MetadataReader reader,
            TypeDefinitionHandle handle,
            byte rawTypeKind) => ConstructorSignatureType.Other;

        public ConstructorSignatureType GetTypeFromReference(
            MetadataReader reader,
            TypeReferenceHandle handle,
            byte rawTypeKind)
        {
            var reference = reader.GetTypeReference(handle);
            return GetTypeReferenceFullName(reader, handle) == "System.String"
                && reference.ResolutionScope.Kind == HandleKind.AssemblyReference
                && IsNetFrameworkCoreAssemblyReference(
                    reader,
                    (AssemblyReferenceHandle)reference.ResolutionScope)
                    ? ConstructorSignatureType.String
                    : ConstructorSignatureType.Other;
        }

        public ConstructorSignatureType GetTypeFromSpecification(
            MetadataReader reader,
            object? genericContext,
            TypeSpecificationHandle handle,
            byte rawTypeKind) => ConstructorSignatureType.Other;
    }

    internal sealed class UnresolvedMetadataTypeException(string message)
        : InvalidOperationException(message)
    {
        /// <summary>Whether a base class, and not only an interface, could not be resolved.</summary>
        internal bool IsBaseClass { get; set; }
    }

    private static string GetTypeDefinitionFullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var definition = reader.GetTypeDefinition(handle);
        var name = reader.GetString(definition.Name);
        if (!definition.GetDeclaringType().IsNil)
            return $"{GetTypeDefinitionFullName(reader, definition.GetDeclaringType())}+{name}";

        var @namespace = reader.GetString(definition.Namespace);
        return string.IsNullOrEmpty(@namespace) ? name : $"{@namespace}.{name}";
    }

    private static string GetTypeReferenceFullName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var reference = reader.GetTypeReference(handle);
        var name = reader.GetString(reference.Name);
        if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
            return $"{GetTypeReferenceFullName(reader, (TypeReferenceHandle)reference.ResolutionScope)}+{name}";

        var @namespace = reader.GetString(reference.Namespace);
        return string.IsNullOrEmpty(@namespace) ? name : $"{@namespace}.{name}";
    }

    private static List<CustomAttributeData> GetPluginStepAttributes(
        Type type,
        IReadOnlySet<RegistrationAttributeKey> trustedRegistrationAttributes)
        => GetTrustedPpdsAttributes(
            type,
            typeof(PluginStepAttribute).FullName!,
            trustedRegistrationAttributes);

    private static List<CustomAttributeData> GetPluginImageAttributes(
        Type type,
        IReadOnlySet<RegistrationAttributeKey> trustedRegistrationAttributes)
        => GetTrustedPpdsAttributes(
            type,
            typeof(PluginImageAttribute).FullName!,
            trustedRegistrationAttributes);

    private static CustomAttributeData? GetCustomApiAttribute(
        Type type,
        IReadOnlySet<RegistrationAttributeKey> trustedRegistrationAttributes)
        => GetTrustedPpdsAttributes(
            type,
            typeof(CustomApiAttribute).FullName!,
            trustedRegistrationAttributes).FirstOrDefault();

    private static bool HasOfficialPpdsPluginsIdentity(AssemblyName assemblyName)
        => string.Equals(assemblyName.Name, PpdsPluginsAssemblyName, StringComparison.Ordinal)
            && string.IsNullOrEmpty(assemblyName.CultureName)
            && assemblyName.GetPublicKeyToken() is { } token
            && token.AsSpan().SequenceEqual(PpdsPluginsPublicKeyToken.AsSpan());

    private static List<CustomAttributeData> GetCustomApiParameterAttributes(
        Type type,
        IReadOnlySet<RegistrationAttributeKey> trustedRegistrationAttributes)
    {
        return GetTrustedPpdsAttributes(
            type,
            typeof(CustomApiParameterAttribute).FullName!,
            trustedRegistrationAttributes);
    }

    private static List<CustomAttributeData> GetTrustedPpdsAttributes(
        Type type,
        string attributeFullName,
        IReadOnlySet<RegistrationAttributeKey> trustedRegistrationAttributes)
    {
        var key = new RegistrationAttributeKey(
            type.FullName ?? type.Name,
            attributeFullName);
        if (!trustedRegistrationAttributes.Contains(key))
            return [];

        var result = new List<CustomAttributeData>();
        foreach (var attribute in type.CustomAttributes)
        {
            try
            {
                if (attribute.AttributeType.FullName == attributeFullName
                    && HasOfficialPpdsPluginsIdentity(attribute.AttributeType.Assembly.GetName()))
                {
                    result.Add(attribute);
                }
            }
            catch (FileNotFoundException)
            {
                // Raw metadata has already bound trusted registrations to the official strong-name
                // identity. An unresolvable lookalike attribute must not prevent those trusted
                // registrations from being read or be materialized into deployment configuration.
            }
        }

        if (result.Count == 0)
        {
            throw new PpdsException(
                ErrorCodes.Operation.Dependency,
                $"Could not resolve trusted PPDS attribute '{attributeFullName}' on type " +
                $"'{type.FullName ?? type.Name}'. Ensure the official PPDS.Plugins dependency is available.");
        }

        return result;
    }

    private static CustomApiConfig MapCustomApiAttribute(
        CustomAttributeData attr,
        Type pluginType,
        List<CustomAttributeData> parameterAttrs)
    {
        var api = new CustomApiConfig
        {
            PluginTypeName = pluginType.FullName ?? pluginType.Name
        };

        foreach (var namedArg in attr.NamedArguments)
        {
            var value = namedArg.TypedValue.Value;
            switch (namedArg.MemberName)
            {
                case "UniqueName":
                    api.UniqueName = value?.ToString() ?? string.Empty;
                    break;
                case "DisplayName":
                    api.DisplayName = value?.ToString() ?? string.Empty;
                    break;
                case "Name":
                    api.Name = value?.ToString();
                    break;
                case "Description":
                    api.Description = value?.ToString();
                    break;
                case "BindingType":
                    var bindingStr = MapBindingTypeValue(value);
                    // Only write non-default (Global = 0)
                    if (bindingStr != "Global")
                        api.BindingType = bindingStr;
                    break;
                case "BoundEntity":
                    api.BoundEntity = value?.ToString();
                    break;
                case "IsFunction":
                    api.IsFunction = value is true;
                    break;
                case "IsPrivate":
                    api.IsPrivate = value is true;
                    break;
                case "ExecutePrivilegeName":
                    api.ExecutePrivilegeName = value?.ToString();
                    break;
                case "AllowedProcessingStepType":
                    var stepTypeStr = MapProcessingStepTypeValue(value);
                    // Only write non-default (None = 0)
                    if (stepTypeStr != "None")
                        api.AllowedProcessingStepType = stepTypeStr;
                    break;
            }
        }

        if (parameterAttrs.Count > 0)
        {
            api.Parameters = parameterAttrs
                .Select(MapCustomApiParameterAttribute)
                .ToList();
        }

        return api;
    }

    private static CustomApiParameterConfig MapCustomApiParameterAttribute(CustomAttributeData attr)
    {
        var param = new CustomApiParameterConfig();

        foreach (var namedArg in attr.NamedArguments)
        {
            var value = namedArg.TypedValue.Value;
            switch (namedArg.MemberName)
            {
                case "Name":
                    param.Name = value?.ToString() ?? string.Empty;
                    break;
                case "UniqueName":
                    param.UniqueName = value?.ToString();
                    break;
                case "DisplayName":
                    param.DisplayName = value?.ToString();
                    break;
                case "Description":
                    param.Description = value?.ToString();
                    break;
                case "Type":
                    param.Type = MapParameterTypeValue(value);
                    break;
                case "LogicalEntityName":
                    param.LogicalEntityName = value?.ToString();
                    break;
                case "IsOptional":
                    param.IsOptional = value is true;
                    break;
                case "Direction":
                    param.Direction = MapParameterDirectionValue(value);
                    break;
            }
        }

        return param;
    }

    private static string MapBindingTypeValue(object? value)
    {
        // ApiBindingType enum: Global=0, Entity=1, EntityCollection=2
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "Global",
                1 => "Entity",
                2 => "EntityCollection",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "Global";
    }

    private static string MapProcessingStepTypeValue(object? value)
    {
        // ApiProcessingStepType enum: None=0, AsyncOnly=1, SyncAndAsync=2
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "None",
                1 => "AsyncOnly",
                2 => "SyncAndAsync",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "None";
    }

    private static string MapParameterTypeValue(object? value)
    {
        // ApiParameterType enum: Boolean=0, DateTime=1, Decimal=2, Entity=3,
        // EntityCollection=4, EntityReference=5, Float=6, Integer=7, Money=8,
        // Picklist=9, String=10, StringArray=11, Guid=12
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "Boolean",
                1 => "DateTime",
                2 => "Decimal",
                3 => "Entity",
                4 => "EntityCollection",
                5 => "EntityReference",
                6 => "Float",
                7 => "Integer",
                8 => "Money",
                9 => "Picklist",
                10 => "String",
                11 => "StringArray",
                12 => "Guid",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "String";
    }

    private static string MapParameterDirectionValue(object? value)
    {
        // ParameterDirection enum: Input=0, Output=1
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "Input",
                1 => "Output",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "Input";
    }

    private static PluginStepConfig MapStepAttribute(CustomAttributeData attr, Type pluginType)
    {
        var step = new PluginStepConfig();

        // Handle constructor arguments
        var ctorParams = attr.Constructor.GetParameters();
        for (var i = 0; i < attr.ConstructorArguments.Count; i++)
        {
            var paramName = ctorParams[i].Name;
            var value = attr.ConstructorArguments[i].Value;

            switch (paramName)
            {
                case "message":
                    step.Message = value?.ToString() ?? string.Empty;
                    break;
                case "entityLogicalName":
                    step.Entity = value?.ToString() ?? string.Empty;
                    break;
                case "stage":
                    step.Stage = MapStageValue(value);
                    break;
            }
        }

        // Handle named arguments
        foreach (var namedArg in attr.NamedArguments)
        {
            var value = namedArg.TypedValue.Value;
            switch (namedArg.MemberName)
            {
                case "Message":
                    step.Message = value?.ToString() ?? string.Empty;
                    break;
                case "EntityLogicalName":
                    step.Entity = value?.ToString() ?? string.Empty;
                    break;
                case "SecondaryEntityLogicalName":
                    step.SecondaryEntity = value?.ToString();
                    break;
                case "Stage":
                    step.Stage = MapStageValue(value);
                    break;
                case "Mode":
                    step.Mode = MapModeValue(value);
                    break;
                case "FilteringAttributes":
                    step.FilteringAttributes = value?.ToString();
                    break;
                case "ExecutionOrder":
                    step.ExecutionOrder = value is int order ? order : 1;
                    break;
                case "Name":
                    step.Name = value?.ToString();
                    break;
                case "UnsecureConfiguration":
                    step.UnsecureConfiguration = value?.ToString();
                    break;
                case "Description":
                    step.Description = value?.ToString();
                    break;
                case "AsyncAutoDelete":
                    step.AsyncAutoDelete = value is true;
                    break;
                case "StepId":
                    step.StepId = value?.ToString();
                    break;
                case "Deployment":
                    // An explicitly declared value is written even when it is the default (ServerOnly = 0).
                    var deploymentStr = MapDeploymentValue(value);
                    step.Deployment = deploymentStr;
                    break;
                case "RunAsUser":
                    step.RunAsUser = value?.ToString();
                    break;
                case "CanBeBypassed":
                    step.CanBeBypassed = value is true;
                    break;
                case "CanUseReadOnlyConnection":
                    step.CanUseReadOnlyConnection = value is true;
                    break;
                case "InvocationSource":
                    // An explicitly declared value is written even when it is the default (Parent = 0).
                    var invocationStr = MapInvocationSourceValue(value);
                    step.InvocationSource = invocationStr;
                    break;
            }
        }

        // Auto-generate name if not specified
        if (string.IsNullOrEmpty(step.Name))
        {
            var typeName = pluginType.Name;
            step.Name = $"{typeName}: {step.Message} of {step.Entity}";
        }

        return step;
    }

    private static PluginImageConfig MapImageAttribute(CustomAttributeData attr)
    {
        var image = new PluginImageConfig();

        // Handle constructor arguments
        var ctorParams = attr.Constructor.GetParameters();
        for (var i = 0; i < attr.ConstructorArguments.Count; i++)
        {
            var paramName = ctorParams[i].Name;
            var value = attr.ConstructorArguments[i].Value;

            switch (paramName)
            {
                case "imageType":
                    image.ImageType = MapImageTypeValue(value);
                    break;
                case "name":
                    image.Name = value?.ToString() ?? string.Empty;
                    break;
                case "attributes":
                    image.Attributes = value?.ToString();
                    break;
            }
        }

        // Handle named arguments
        foreach (var namedArg in attr.NamedArguments)
        {
            var value = namedArg.TypedValue.Value;
            switch (namedArg.MemberName)
            {
                case "ImageType":
                    image.ImageType = MapImageTypeValue(value);
                    break;
                case "Name":
                    image.Name = value?.ToString() ?? string.Empty;
                    break;
                case "Attributes":
                    image.Attributes = value?.ToString();
                    break;
                case "EntityAlias":
                    image.EntityAlias = value?.ToString();
                    break;
                case "Description":
                    image.Description = value?.ToString();
                    break;
                case "MessagePropertyName":
                    image.MessagePropertyName = value?.ToString();
                    break;
            }
        }

        // Default entityAlias to name if not explicitly specified
        image.EntityAlias ??= image.Name;

        return image;
    }

    private static string? GetStepId(CustomAttributeData attribute) =>
        attribute.NamedArguments.FirstOrDefault(na => na.MemberName == "StepId").TypedValue.Value?.ToString();

    private static bool MatchesStep(CustomAttributeData imageAttr, CustomAttributeData stepAttr)
    {
        var imageStepId = GetStepId(imageAttr);
        var stepStepId = GetStepId(stepAttr);

        // If image has no StepId, it applies to all steps (or the only step)
        if (string.IsNullOrEmpty(imageStepId))
            return true;

        // If image has StepId, it must match the step's StepId
        return string.Equals(imageStepId, stepStepId, StringComparison.Ordinal);
    }

    private static string MapStageValue(object? value)
    {
        // Handle enum by underlying value
        if (value is int intValue)
        {
            return intValue switch
            {
                10 => "PreValidation",
                20 => "PreOperation",
                30 => "MainOperation",
                40 => "PostOperation",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "PostOperation";
    }

    private static string MapModeValue(object? value)
    {
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "Synchronous",
                1 => "Asynchronous",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "Synchronous";
    }

    private static string MapImageTypeValue(object? value)
    {
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "PreImage",
                1 => "PostImage",
                2 => "Both",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "PreImage";
    }

    private static string MapDeploymentValue(object? value)
    {
        // PluginDeployment enum: ServerOnly=0, Offline=1, Both=2
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "ServerOnly",
                1 => "Offline",
                2 => "Both",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "ServerOnly";
    }

    private static string MapInvocationSourceValue(object? value)
    {
        // PluginInvocationSource enum: Parent=0, Child=1
        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "Parent",
                1 => "Child",
                _ => intValue.ToString()
            };
        }

        return value?.ToString() ?? "Parent";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _metadataLoadContext.Dispose();
        _disposed = true;
    }
}
