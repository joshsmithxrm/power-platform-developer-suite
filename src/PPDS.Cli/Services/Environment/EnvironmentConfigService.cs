using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Environment;

/// <summary>
/// Default implementation of <see cref="IEnvironmentConfigService"/>.
/// </summary>
/// <remarks>
/// A change that lowers an environment's write protection (see
/// <see cref="WriteProtectionResolver.FindLowering"/>) is itself a protected action: it is saved only
/// with a confirmation naming the environment, and never on a host whose
/// <see cref="ProtectionLoweringPolicy"/> refuses it (#1829). Every surface saves through this service,
/// so none can skip the rule.
/// </remarks>
public sealed class EnvironmentConfigService : IEnvironmentConfigService
{
    /// <summary>
    /// Built-in type defaults. User overrides in environments.json take precedence.
    /// </summary>
    private static readonly Dictionary<EnvironmentType, EnvironmentColor> BuiltInTypeDefaults = new()
    {
        [EnvironmentType.Production] = EnvironmentColor.Red,
        [EnvironmentType.Sandbox] = EnvironmentColor.Brown,
        [EnvironmentType.Development] = EnvironmentColor.Green,
        [EnvironmentType.Test] = EnvironmentColor.Yellow,
        [EnvironmentType.Trial] = EnvironmentColor.Cyan,
    };

    private readonly EnvironmentConfigStore _store;
    private readonly ProtectionLoweringPolicy _loweringPolicy;

    /// <summary>Creates the service. Lowering protection needs a confirmation unless <paramref name="loweringPolicy"/> refuses it outright.</summary>
    public EnvironmentConfigService(EnvironmentConfigStore store, ProtectionLoweringPolicy? loweringPolicy = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _loweringPolicy = loweringPolicy ?? ProtectionLoweringPolicy.RequireConfirmation;
    }

    public async Task<EnvironmentConfig?> GetConfigAsync(string url, CancellationToken ct = default)
        => await _store.GetConfigAsync(url, ct).ConfigureAwait(false)
            ?? (HostAsAddress(url) is { } address ? await _store.GetConfigAsync(address, ct).ConfigureAwait(false) : null);

    public async Task<EnvironmentConfig?> FindSavedChoiceAsync(IEnumerable<string> addresses, CancellationToken ct = default)
    {
        static string? Host(string address) => Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ? uri.IdnHost : null;

        var hosts = addresses.Select(Host).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Read from the file, not the cache: another process may just have saved the type.
        var collection = await _store.ReloadAsync(ct).ConfigureAwait(false);
        return collection.Environments
            .Where(e => WriteProtectionResolver.HasSavedChoice(e) && Host(e.Url) is { } host && hosts.Contains(host))
            .MaxBy(e => WriteProtectionResolver.ResolveForConfirmation(e));
    }

    public async Task<IReadOnlyList<EnvironmentConfig>> GetAllConfigsAsync(CancellationToken ct = default)
    {
        var collection = await _store.LoadAsync(ct).ConfigureAwait(false);
        return collection.Environments.AsReadOnly();
    }

    public async Task<EnvironmentConfig> SaveConfigAsync(
        string url, string? label = null, EnvironmentType? type = null, EnvironmentColor? color = null,
        bool clearColor = false,
        string? confirmLowerProtection = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        url = AddressToSave(url);
        if (type is { } requested && !Enum.IsDefined(requested))
            throw new PpdsException(ErrorCodes.Validation.InvalidArguments,
                $"Invalid environment type '{requested}'. Valid values: {string.Join(", ", Enum.GetNames<EnvironmentType>())}.");

        // The store re-reads the file under its lock and calls the check with the entry as it is on disk
        // and the entry it is about to write, so the decision is made on the state the save replaces, not
        // on a cache another process may have outdated (#1829).
        return await _store.SaveConfigAsync(
            url, label, type, color, clearColor, discoveredType: null, profileName: null,
            validate: (before, after) => EnsureLoweringAllowed(Assess(url, before, after), confirmLowerProtection),
            ct).ConfigureAwait(false);
    }

    public async Task<ProtectionChangeAssessment> AssessConfigChangeAsync(
        string url, EnvironmentType? type, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        url = AddressToSave(url);
        var before = await ReadFreshAsync(url, ct).ConfigureAwait(false);

        // Label and colour never affect protection; only the type does (an explicit protection value
        // cannot be set through this service). Creating an entry without a type changes nothing either:
        // with no entry and with an entry without a type, the type the environment reports decides.
        var after = new EnvironmentConfig
        {
            Url = before?.Url ?? EnvironmentConfig.NormalizeUrl(url),
            Type = type ?? before?.Type,
            Protection = before?.Protection,
            DiscoveredType = before?.DiscoveredType
        };

        return Assess(url, before, after);
    }

    public async Task<ProtectionChangeAssessment> AssessConfigRemovalAsync(string url, CancellationToken ct = default)
        => Assess(url, await ReadFreshAsync(url, ct).ConfigureAwait(false), after: null);

    public async Task<bool> RemoveConfigAsync(string url, string? confirmLowerProtection = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        // The check and the removal are one step on the freshly read file, so a type that another process raises
        // meanwhile is not removed unasked, and the rest of the file is kept as it is on disk.
        return await _store.UpdateAsync(collection =>
        {
            var before = FindEntry(collection, url);
            EnsureLoweringAllowed(Assess(url, before, after: null), confirmLowerProtection);
            return before is not null && collection.Environments.Remove(before);
        }, ct).ConfigureAwait(false);
    }

    private static ProtectionChangeAssessment Assess(string url, EnvironmentConfig? before, EnvironmentConfig? after)
        => new(url, before?.Type, after?.Type, WriteProtectionResolver.FindLowering(before, after),
            after is null ? null : DescribeDiscoveryContradiction(before, after), RemovesEntry: after is null);

    /// <summary>
    /// The https address of a host typed without a scheme, as <c>--environment</c> and <c>env select</c> accept it;
    /// null for anything else, such as a full address or a name.
    /// </summary>
    private static string? HostAsAddress(string url)
    {
        var typed = url.Trim();
        return !typed.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate("https://" + typed, UriKind.Absolute, out var uri) && uri.Host.Contains('.')
            ? "https://" + typed
            : null;
    }

    /// <summary>The address to save an entry under. No lookup finds an entry saved under anything but an http or https address.</summary>
    private static string AddressToSave(string url)
    {
        if (HostAsAddress(url) is { } address)
            return address;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            return url;

        throw new PpdsException(ErrorCodes.Validation.InvalidArguments,
            $"'{url}' is not the address of an environment. Give its URL, for example https://org.crm.dynamics.com. No change was saved.");
    }

    /// <summary>
    /// The entry saved under exactly this address, otherwise the one for a host typed without its scheme. Earlier versions
    /// saved such a host, or a name, as it was typed, so that entry comes first: it could not be removed otherwise.
    /// </summary>
    private static EnvironmentConfig? FindEntry(EnvironmentConfigCollection collection, string url)
    {
        EnvironmentConfig? Under(string address)
        {
            var normalized = EnvironmentConfig.NormalizeUrl(address);
            return collection.Environments.FirstOrDefault(e => EnvironmentConfig.NormalizeUrl(e.Url) == normalized);
        }

        return Under(url) ?? (HostAsAddress(url) is { } address ? Under(address) : null);
    }

    /// <summary>The entry as it is in the file now, not as this store's cache last saw it.</summary>
    private async Task<EnvironmentConfig?> ReadFreshAsync(string url, CancellationToken ct)
    {
        EnvironmentConfig? found = null;
        await _store.UpdateAsync(collection =>
        {
            found = FindEntry(collection, url);
            return false; // read only: nothing is written
        }, ct).ConfigureAwait(false);
        return found;
    }

    private void EnsureLoweringAllowed(ProtectionChangeAssessment assessment, string? confirmLowerProtection)
    {
        if (!assessment.LowersProtection)
            return;

        var target = assessment.EnvironmentUrl;
        if (!_loweringPolicy.AllowsConfirmedLowering)
        {
            throw new PpdsException(EnvironmentConfirmationErrorCodes.ProtectionLoweringRefused,
                $"{assessment.Describe()} This server does not change an environment's protection; " +
                "change it from the PPDS CLI or the VS Code extension. No change was saved.");
        }

        if (confirmLowerProtection is null)
        {
            throw new PpdsException(EnvironmentConfirmationErrorCodes.ProtectionLoweringConfirmationRequired,
                $"{assessment.Describe()} " +
                (assessment.RemovesEntry ? "" : "Writes there would no longer ask for the confirmation they ask for now. ") +
                "The change needs a confirmation that names this environment. No change was saved.");
        }

        var address = HostAsAddress(target) ?? target;
        // An entry saved under a name has no address to compare; only that same name confirms it.
        var confirmed = EnvironmentConfirmationService.NormalizeOrganizationUrl(address) is null
            ? EnvironmentConfig.NormalizeUrl(target) == EnvironmentConfig.NormalizeUrl(confirmLowerProtection)
            : string.Equals(
                EnvironmentConfirmationService.NormalizeUrl(address),
                EnvironmentConfirmationService.NormalizeUrl(HostAsAddress(confirmLowerProtection) ?? confirmLowerProtection),
                StringComparison.Ordinal);
        if (!confirmed)
        {
            throw new PpdsException(EnvironmentConfirmationErrorCodes.TargetMismatch,
                $"The acknowledgement does not name the environment being changed ('{target}'). No change was saved.");
        }
    }

    private static string? DescribeDiscoveryContradiction(EnvironmentConfig? before, EnvironmentConfig after)
    {
        var discovered = ParseDiscoveryType(before?.DiscoveredType);
        if (discovered == EnvironmentType.Unknown || after.Type is null || after.Type == discovered)
            return null;

        return WriteProtectionResolver.Resolve(discovered, null) > WriteProtectionResolver.ResolveForConfirmation(after)
            ? $"Discovery reports this environment as {discovered}."
            : null;
    }

    // Type defaults are colours only, but writing the whole collection from the cache would also write
    // back stale environment entries (and their types); UpdateAsync changes the freshly read file.
    public async Task SaveTypeDefaultAsync(EnvironmentType typeName, EnvironmentColor color, CancellationToken ct = default)
        => await _store.UpdateAsync(collection =>
        {
            collection.TypeDefaults[typeName] = color;
            return true;
        }, ct).ConfigureAwait(false);

    public async Task<bool> RemoveTypeDefaultAsync(EnvironmentType typeName, CancellationToken ct = default)
        => await _store.UpdateAsync(collection => collection.TypeDefaults.Remove(typeName), ct).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<EnvironmentType, EnvironmentColor>> GetAllTypeDefaultsAsync(CancellationToken ct = default)
    {
        var collection = await _store.LoadAsync(ct).ConfigureAwait(false);
        var merged = new Dictionary<EnvironmentType, EnvironmentColor>(BuiltInTypeDefaults);
        foreach (var (key, value) in collection.TypeDefaults)
        {
            merged[key] = value;
        }
        return merged;
    }

    public async Task<EnvironmentColor> ResolveColorAsync(string url, CancellationToken ct = default)
    {
        var config = await _store.GetConfigAsync(url, ct).ConfigureAwait(false);

        // Priority 1: per-environment explicit color
        if (config is not null && config.Color != null)
            return config.Color.Value;

        // Priority 2: type-based color (resolve type first)
        var envType = config?.Type ?? DetectTypeFromUrl(url);
        if (envType != EnvironmentType.Unknown)
        {
            var allDefaults = await GetAllTypeDefaultsAsync(ct).ConfigureAwait(false);
            if (allDefaults.TryGetValue(envType, out var typeColor))
                return typeColor;
        }

        // Priority 3: fallback
        return EnvironmentColor.Gray;
    }

    public async Task<EnvironmentType> ResolveTypeAsync(string url, string? discoveredType = null, CancellationToken ct = default)
    {
        // Priority 1: user config type
        var config = await _store.GetConfigAsync(url, ct).ConfigureAwait(false);
        if (config?.Type != null)
            return config.Type.Value;

        // Priority 2: discovery API type
        if (!string.IsNullOrWhiteSpace(discoveredType))
        {
            var parsed = ParseDiscoveryType(discoveredType);
            if (parsed != EnvironmentType.Unknown)
                return parsed;
        }

        // Priority 3: URL heuristics
        var heuristic = DetectTypeFromUrl(url);
        if (heuristic != EnvironmentType.Unknown)
            return heuristic;

        return EnvironmentType.Unknown;
    }

    public async Task<string?> ResolveLabelAsync(string url, CancellationToken ct = default)
    {
        var config = await _store.GetConfigAsync(url, ct).ConfigureAwait(false);
        return config?.Label;
    }

    /// <summary>
    /// Maps Discovery API type strings to EnvironmentType enum values.
    /// </summary>
    public static EnvironmentType ParseDiscoveryType(string? discoveryType) => discoveryType?.ToLowerInvariant() switch
    {
        "production" => EnvironmentType.Production,
        "sandbox" => EnvironmentType.Sandbox,
        "developer" => EnvironmentType.Development,
        "development" => EnvironmentType.Development,
        "trial" => EnvironmentType.Trial,
        "test" => EnvironmentType.Test,
        _ => EnvironmentType.Unknown
    };

    #region URL Heuristics (fallback only)

    private static readonly string[] DevKeywords = ["dev", "develop", "development"];
    private static readonly string[] TestKeywords = ["test", "qa", "uat"];
    private static readonly string[] TrialKeywords = ["trial", "demo", "preview"];

    /// <summary>
    /// Last-resort keyword-based detection from the org name portion of the URL.
    /// Only used when no user config or Discovery API type exists.
    /// Does NOT use the CRM regional suffix (crm, crm2, crm4, etc.) — those
    /// indicate geographic region, not environment type.
    /// </summary>
    /// <remarks>
    /// Extracts the org name (subdomain before the first dot) from the URL hostname,
    /// splits it on common delimiters (-, ., _), and checks for exact segment matches
    /// to avoid false positives (e.g., "adventureworks" matching "dev").
    /// </remarks>
    internal static EnvironmentType DetectTypeFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return EnvironmentType.Unknown;

        var segments = ExtractOrgSegments(url);
        if (segments.Length == 0) return EnvironmentType.Unknown;

        if (segments.Any(s => DevKeywords.Any(k => s.Equals(k, StringComparison.OrdinalIgnoreCase))))
            return EnvironmentType.Development;
        if (segments.Any(s => TestKeywords.Any(k => s.Equals(k, StringComparison.OrdinalIgnoreCase))))
            return EnvironmentType.Test;
        if (segments.Any(s => TrialKeywords.Any(k => s.Equals(k, StringComparison.OrdinalIgnoreCase))))
            return EnvironmentType.Trial;

        return EnvironmentType.Unknown;
    }

    /// <summary>
    /// Extracts the org name from a URL hostname and splits it into segments.
    /// For "https://contoso-dev.crm.dynamics.com", returns ["contoso", "dev"].
    /// </summary>
    private static string[] ExtractOrgSegments(string url)
    {
        try
        {
            string host;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                host = uri.Host;
            }
            else
            {
                // Fallback: treat the whole string as a potential hostname
                host = url;
            }

            // The org name is the subdomain before the first dot
            var dotIndex = host.IndexOf('.');
            var orgName = dotIndex > 0 ? host[..dotIndex] : host;

            return orgName.Split(['-', '.', '_'], StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            return [];
        }
    }

    #endregion
}
