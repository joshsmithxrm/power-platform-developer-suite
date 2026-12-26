using System.Net;
using System.Text.Json;
using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure;

namespace PPDS.Cli.Services.UpdateCheck;

/// <summary>Reads the warnings for a PPDS package from the registration data of nuget.org.</summary>
/// <remarks>
/// The answer is kept in one file per package and version, in <c>version-warnings</c> under
/// <see cref="CliDataPaths.DataDirectory"/>. The CLI, the MCP server and the CLI inside PPDS for VS Code can be different
/// versions that share the folder, and none may replace the answer of another. It is not part of <c>update-check.json</c>
/// because CLI versions that do not know the warnings write that file too.
/// </remarks>
public sealed class VersionWarningService : IVersionWarningService
{
    private const string RegistrationHost = "api.nuget.org";
    private const int MaxResponseBytes = 10 * 1024 * 1024;
    private const int MaxVersionLength = 64;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _packageId;
    private readonly NuGetVersion? _version;
    private readonly HttpMessageHandler? _handler;
    private readonly string _statePath;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Creates the service for the running CLI.</summary>
    public VersionWarningService()
        : this(InstallLocation.CliPackageId, ErrorOutput.Version)
    {
    }

    /// <summary>Creates the service for a version of a package.</summary>
    /// <param name="packageId">The package on nuget.org.</param>
    /// <param name="version">The running version. Without a readable version there is never a warning.</param>
    /// <param name="handler">Answers the requests instead of the network, for tests.</param>
    /// <param name="stateFolder">Where the answer is kept; null for the PPDS data folder.</param>
    public VersionWarningService(string packageId, string version, HttpMessageHandler? handler = null, string? stateFolder = null)
    {
        _packageId = packageId;
        NuGetVersion.TryParse(version, out _version);
        _handler = handler;
        _statePath = Path.Combine(stateFolder ?? CliDataPaths.VersionWarningsDirectory, $"{packageId}.{_version}.json".ToLowerInvariant());
    }

    /// <inheritdoc/>
    public VersionWarning? GetLastKnown() => ReadState()?.Warning;

    /// <inheritdoc/>
    public async Task<VersionWarning?> RefreshIfStaleAsync(CancellationToken cancellationToken = default)
    {
        if (_version is null || (ReadState() is { } state && UpdateCheckService.IsFresh(state.CheckedAt, Clock.GetUtcNow())))
            return null;

        return (await CheckAsync(cancellationToken).ConfigureAwait(false)).Warning;
    }

    /// <inheritdoc/>
    public async Task<(bool Checked, VersionWarning? Warning)> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (_version is null)
            return (false, null);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CheckTimeout);

            var warning = FindWarning(_version, await FetchVersionsAsync(_version, timeout.Token).ConfigureAwait(false));
            await WriteStateAsync(new State(Clock.GetUtcNow(), warning), timeout.Token).ConfigureAwait(false);
            return (true, warning);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // No network, or an answer that cannot be read. The last known answer stays.
            return (false, null);
        }
    }

    /// <summary>One version in the registration data.</summary>
    private sealed record PublishedVersion(NuGetVersion Version, bool Listed, VersionWarning? Warning);

    private static VersionWarning? FindWarning(NuGetVersion current, IReadOnlyList<PublishedVersion> versions)
    {
        if (versions.FirstOrDefault(v => v.Version == current)?.Warning is not { } warning)
            return null;

        // dotnet tool update installs the highest listed version, with --prerelease also counting pre-releases.
        var listed = versions.Where(v => v.Listed).OrderByDescending(v => v.Version).ToList();
        var stable = listed.Where(v => !v.Version.IsPreRelease).ToList();

        // A pre-release is only offered to someone who has one.
        var target = Newest(stable);
        var preRelease = target is null && current.IsPreRelease;
        if (preRelease)
            target = Newest(listed);

        if (target is null)
            return warning;

        string? option = null;
        if (target != (preRelease ? listed : stable)[0].Version)
            option = $"--version {target}";
        else if (preRelease)
            option = "--prerelease";

        return warning with { UpdateTo = target.ToString(), UpdateOption = option };

        NuGetVersion? Newest(List<PublishedVersion> from) =>
            from.FirstOrDefault(v => v.Version > current && v.Warning is null)?.Version;
    }

    /// <summary>Reads the current version and all newer ones. The index holds the versions, or names pages that hold them.</summary>
    private async Task<List<PublishedVersion>> FetchVersionsAsync(NuGetVersion current, CancellationToken cancellationToken)
    {
        // The registration data is sent compressed whatever the request asks for.
        using var client = _handler is not null
            ? new HttpClient(_handler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All });
        client.MaxResponseContentBufferSize = MaxResponseBytes;

        using var index = await GetAsync(
            client, $"https://{RegistrationHost}/v3/registration5-gz-semver2/{_packageId.ToLowerInvariant()}/index.json", cancellationToken)
            .ConfigureAwait(false);

        var versions = new List<PublishedVersion>();
        foreach (var page in index.RootElement.GetProperty("items").EnumerateArray())
        {
            // Pages are ranges of versions. One that ends before the current version has nothing of interest.
            if (NuGetVersion.TryParse(Text(page, "upper"), out var upper) && upper < current)
                continue;

            if (page.TryGetProperty("items", out var items))
            {
                AddVersions(items, versions);
                continue;
            }

            using var separate = await GetAsync(client, Text(page, "@id"), cancellationToken).ConfigureAwait(false);
            AddVersions(separate.RootElement.GetProperty("items"), versions);
        }

        return versions;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, string? address, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals(RegistrationHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The registration data names a page outside nuget.org.");
        }

        return JsonDocument.Parse(await client.GetByteArrayAsync(uri, cancellationToken).ConfigureAwait(false));
    }

    private static void AddVersions(JsonElement items, List<PublishedVersion> versions)
    {
        foreach (var item in items.EnumerateArray())
        {
            var entry = item.GetProperty("catalogEntry");
            var text = Text(entry, "version");
            // Only the characters of a SemVer version: it becomes part of a command that the user is told to run.
            if (text is null or { Length: > MaxVersionLength } || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+')
                || !NuGetVersion.TryParse(text, out var version))
            {
                continue;
            }

            var listed = !entry.TryGetProperty("listed", out var value) || value.ValueKind != JsonValueKind.False;
            versions.Add(new PublishedVersion(version!, listed, ReadWarning(version!, entry)));
        }
    }

    private static VersionWarning? ReadWarning(NuGetVersion version, JsonElement entry)
    {
        var deprecated = entry.TryGetProperty("deprecation", out var deprecation) && deprecation.ValueKind == JsonValueKind.Object;
        var vulnerabilities = Items(entry, "vulnerabilities")
            .Select(v => new VersionVulnerability(Text(v, "severity"), Text(v, "advisoryUrl")))
            .ToList();
        if (!deprecated && vulnerabilities.Count == 0)
            return null;

        return new VersionWarning
        {
            Version = version.ToString(),
            Message = deprecated ? Text(deprecation, "message") : null,
            Reasons = deprecated
                ? [.. Items(deprecation, "reasons").Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)]
                : [],
            Vulnerabilities = vulnerabilities
        };
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>What is kept: when nuget.org was asked, and the warning if there was one.</summary>
    private sealed record State(DateTimeOffset CheckedAt, VersionWarning? Warning);

    private State? ReadState()
    {
        try
        {
            if (_version is null || !File.Exists(_statePath))
                return null;

            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(_statePath), JsonOptions);
            return state?.Warning is null || IsUsable(state.Warning) ? state : null;
        }
        catch
        {
            // A damaged file is replaced by the next check.
            return null;
        }
    }

    /// <summary>JSON can hold null where the type says otherwise, and the file can be damaged or be about another version.</summary>
    private bool IsUsable(VersionWarning warning) =>
        warning.Version == _version!.ToString()
        && warning.Reasons is { } reasons && reasons.All(reason => reason is not null)
        && warning.Vulnerabilities is { } vulnerabilities && vulnerabilities.All(vulnerability => vulnerability is not null);

    private async Task WriteStateAsync(State state, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var temporary = _statePath + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state, JsonOptions), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _statePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The answer cannot be kept; the next command asks again.
        }
    }
}
