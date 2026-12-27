using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.WebResources;

/// <summary>
/// Local tracking file written to <c>&lt;folder&gt;/.ppds/webresources.json</c>
/// after a pull operation. Used by push to detect local edits and server conflicts.
/// </summary>
/// <param name="Version">Schema version for forward compatibility.</param>
/// <param name="EnvironmentUrl">Environment URL the resources were pulled from.</param>
/// <param name="Solution">Solution unique name used as filter (null if unfiltered).</param>
/// <param name="StripPrefix">Whether publisher prefix was stripped from local paths.</param>
/// <param name="PulledAt">UTC timestamp of the pull operation.</param>
/// <param name="Resources">Map keyed by Dataverse web resource name.</param>
public sealed record WebResourceTrackingFile(
    int Version,
    string EnvironmentUrl,
    string? Solution,
    bool StripPrefix,
    DateTime PulledAt,
    IReadOnlyDictionary<string, TrackedResource> Resources)
{
    /// <summary>The relative tracking-file path within the target folder.</summary>
    public const string TrackingFileRelativePath = ".ppds/webresources.json";

    /// <summary>Current schema version.</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Schema version written while any entry carries a <see cref="TrackedResource.Pending"/> write. A CLI that
    /// only knows version 1 refuses such a file ("newer than supported") instead of ignoring the pending write.
    /// Once no entry is pending the file is written as <see cref="CurrentVersion"/> again.
    /// </summary>
    public const int PendingWriteVersion = 2;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Reads the tracking file from the target folder. Returns null if the file does not exist.
    /// </summary>
    public static async Task<WebResourceTrackingFile?> ReadAsync(string folder, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(folder, TrackingFileRelativePath);
        if (!File.Exists(path))
        {
            return null;
        }

        WebResourceTrackingFile? deserialized;
        try
        {
            await using var stream = File.OpenRead(path);
            deserialized = await JsonSerializer.DeserializeAsync<WebResourceTrackingFile>(stream, SerializerOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            // Don't leak internal type names from System.Text.Json into user-facing output.
            throw new PpdsException(
                ErrorCodes.Validation.SchemaInvalid,
                $"Tracking file '{TrackingFileRelativePath}' in '{folder}' is corrupt or malformed. Re-run 'ppds webresources pull {folder}' to recreate it.",
                ex);
        }

        if (deserialized is null)
        {
            return null;
        }

        if (deserialized.Version > PendingWriteVersion)
        {
            throw new PpdsException(
                ErrorCodes.Validation.SchemaInvalid,
                $"Tracking file schema version {deserialized.Version} is newer than supported version {PendingWriteVersion}. Update the PPDS CLI.");
        }

        if (deserialized.Version < 1)
        {
            throw new PpdsException(
                ErrorCodes.Validation.SchemaInvalid,
                $"Tracking file '{TrackingFileRelativePath}' in '{folder}' is missing or has an invalid 'version' field (expected 1). Re-run 'ppds webresources pull {folder}' to recreate it.");
        }

        // Rebuild Resources with OrdinalIgnoreCase so lookups match the comparer used at pull time.
        var resources = new Dictionary<string, TrackedResource>(deserialized.Resources, StringComparer.OrdinalIgnoreCase);
        return deserialized with { Resources = resources };
    }

    /// <summary>
    /// Writes the tracking file to the target folder, creating the <c>.ppds</c> subdirectory if needed.
    /// </summary>
    public static async Task WriteAsync(string folder, WebResourceTrackingFile trackingFile, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(folder, TrackingFileRelativePath);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // The version follows the content: a pending write must not be readable by a CLI that would ignore it.
        var hasPending = trackingFile.Resources.Values.Any(r => r.Pending is not null);
        var toWrite = trackingFile with { Version = hasPending ? PendingWriteVersion : CurrentVersion };

        // Atomic write: serialize to a sibling .tmp file then rename, so a crash
        // mid-serialize cannot leave the canonical tracking file truncated or corrupt.
        var tempPath = path + ".tmp";
        try
        {
            // CreateNew never writes through a link that is already there. Delete removes the link, not its target.
            File.Delete(tempPath);
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, toWrite, SerializerOptions, cancellationToken);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>
    /// Computes a SHA256 hash of the file's bytes, formatted as <c>sha256:&lt;hex&gt;</c>.
    /// Operates on raw bytes so the hash is platform- and line-ending-independent.
    /// </summary>
    public static async Task<string> ComputeHashAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, cancellationToken);
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Computes a SHA256 hash of the given bytes in the same <c>sha256:&lt;hex&gt;</c> format as
    /// <see cref="ComputeHashAsync"/>, so a hash of bytes already read compares with a hash of the file.
    /// </summary>
    public static string ComputeHash(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}

/// <summary>
/// Per-resource tracking entry recorded by pull and consumed by push.
/// </summary>
/// <param name="Id">The Dataverse web resource GUID.</param>
/// <param name="ModifiedOn">The server's <c>modifiedon</c> at the last verified baseline (pull, or a push whose
/// content was read back from the draft). Conflict-detection baseline.</param>
/// <param name="Hash">SHA256 hash of the local file bytes at the last verified baseline, in <c>sha256:&lt;hex&gt;</c> format.</param>
/// <param name="LocalPath">Path relative to the folder root (may differ from <c>name</c> if prefix stripped).</param>
/// <param name="WebResourceType">The Dataverse web resource type code (1-12).</param>
public sealed record TrackedResource(
    Guid Id,
    DateTime? ModifiedOn,
    string Hash,
    string LocalPath,
    int WebResourceType)
{
    /// <summary>
    /// SHA256 of the UTF-8 encoding of the server draft text at the last verified baseline (the text pulled, or the
    /// text a confirmed push sent), in <c>sha256:&lt;hex&gt;</c> format. Recorded alongside <see cref="Hash"/> and
    /// <see cref="ModifiedOn"/>, because the file bytes can differ from the text (a byte-order mark, invalid UTF-8),
    /// so <see cref="Hash"/> cannot prove what the server held. Null when not recorded (an entry written before
    /// this field existed, or a binary entry): the baseline text is then unknown, and an unconfirmed push is never
    /// retried automatically on the strength of a matching modified time alone.
    /// </summary>
    public string? ContentHash { get; init; }

    /// <summary>
    /// A push to the recorded environment that was sent (or may have been sent) but whose result has not yet been
    /// confirmed by reading the draft back, or that was to be published and is not. Null when there is none. While set, <see cref="Hash"/> and
    /// <see cref="ModifiedOn"/> stay at the last verified baseline, and the next push reconciles the entry with the
    /// server before it uploads anything for this resource.
    /// </summary>
    public PendingWrite? Pending { get; init; }
}

/// <summary>
/// The content of an unconfirmed push. Two hashes are kept because the text sent is decoded from the file
/// (a byte-order mark is dropped, invalid UTF-8 is replaced), so the file bytes and the sent text can differ.
/// </summary>
/// <param name="FileHash">SHA256 of the local file bytes that were read and sent (local change detection).</param>
/// <param name="ContentHash">SHA256 of the UTF-8 encoding of the text that was sent (compared with the server draft).</param>
/// <param name="Publish">
/// The push was to publish the text too. The entry then stays pending until that is done, also when the draft is known
/// to hold the text: a settled entry counts as unchanged, and no later push would publish it (#2098).
/// </param>
public sealed record PendingWrite(
    string FileHash,
    string ContentHash,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Publish = false);
