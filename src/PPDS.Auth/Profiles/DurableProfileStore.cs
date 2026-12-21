using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PPDS.Auth.Profiles;

internal sealed class DurableProfileDocument
{
    public required int Version { get; init; }
    public required Guid StoreId { get; init; }
    public required bool Imported { get; init; }
    public Guid? ActiveProfileId { get; set; }
    public required Dictionary<Guid, AuthProfile> Profiles { get; init; }
}

/// <summary>Explicit-path metadata store for the 2.0 transition. Opening it never imports profiles or consults credentials.</summary>
public sealed class DurableProfileStore
{
    private const int Version = 3;
    private static readonly JsonSerializerOptions Options = new(ProfileStore.JsonOptions)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly string _path;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Opens an explicit destination path. Initialization and legacy import are separate, deliberate operations.</summary>
    public DurableProfileStore(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        _path = Path.GetFullPath(destinationPath);
        CheckDestination(_path);
    }

    // Allows the interruption and source-drift cases to stop at the real publication boundary.
    internal Func<Task>? BeforeImportPublicationAsync { get; set; }

    /// <summary>Creates an empty independent store. An existing destination is always preserved.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var files = new ProfileStore(_path);
        var target = Destination(files);
        using var held = await files.AcquireFileLockAsync(target, cancellationToken).ConfigureAwait(false);
        await PublishNewAsync(target, Empty(imported: false), null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Imports supported indexed legacy metadata once. Returns false when a previous import already initialized the destination.</summary>
    public async Task<bool> ImportAsync(string legacyPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyPath);
        using var files = new ProfileStore(_path);
        var suppliedSource = Path.GetFullPath(legacyPath);
        var target = Destination(files);
        CheckSourcePath(suppliedSource, target);

        using var held = await files.AcquireFileLockAsync(target, cancellationToken).ConfigureAwait(false);
        DurableProfileDocument? existing;
        try { existing = await ReadAsync(target, cancellationToken).ConfigureAwait(false); }
        catch (FileNotFoundException) { existing = null; }
        if (existing != null)
        {
            if (existing.Imported) return false;
            throw new ProfileConflictException(target, "the destination was initialized independently.");
        }

        using var legacyFiles = new ProfileStore(suppliedSource);
        var source = legacyFiles.ResolveTarget();
        CheckSourcePath(source, target);
        // Cooperate with legacy writers that already have a lock. Never create a sidecar in the source directory.
        using var sourceLock = await LockExistingSourceAsync(legacyFiles, source, cancellationToken).ConfigureAwait(false);
        var original = await File.ReadAllBytesAsync(source, cancellationToken).ConfigureAwait(false);
        var document = ImportDocument(original);
        await PublishNewAsync(target, document, async () =>
        {
            if (BeforeImportPublicationAsync != null)
                await BeforeImportPublicationAsync().ConfigureAwait(false);
            var latest = await File.ReadAllBytesAsync(suppliedSource, cancellationToken).ConfigureAwait(false);
            if (!original.AsSpan().SequenceEqual(latest))
                throw new ProfileConflictException(source, "the legacy source changed during import. Retry with older writers idle.");
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Reads an initialized store, validating its schema, selection and record identities.</summary>
    public async Task<ProfileStoreSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        using var files = new ProfileStore(_path);
        var target = Destination(files);
        var document = await ReadAsync(target, cancellationToken).ConfigureAwait(false);
        return new ProfileStoreSnapshot(document, JsonSerializer.Serialize(document, Options), target);
    }

    /// <summary>Merges one snapshot under the writer lock by permanent record ID. Reload after a successful save or a conflict.</summary>
    public async Task SaveAsync(ProfileStoreSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var files = new ProfileStore(_path);
        var target = Destination(files);
        using var held = await files.AcquireFileLockAsync(target, cancellationToken).ConfigureAwait(false);
        if (snapshot.Saved) throw new InvalidOperationException("Reload the profile store after a successful save.");
        var current = await ReadAsync(target, cancellationToken).ConfigureAwait(false);
        var baseline = JsonSerializer.Deserialize<DurableProfileDocument>(snapshot.Baseline, Options)!;
        if (!string.Equals(snapshot.OriginPath, target, PathComparison) || baseline.StoreId != current.StoreId || baseline.Imported != current.Imported)
            throw new ProfileConflictException(target, "the snapshot belongs to a different store.");
        foreach (var id in baseline.Profiles.Keys.Union(snapshot.Profiles.Keys))
        {
            baseline.Profiles.TryGetValue(id, out var old);
            snapshot.Profiles.TryGetValue(id, out var mine);
            current.Profiles.TryGetValue(id, out var theirs);
            var b = AsObject(old);
            var m = AsObject(mine);
            var t = AsObject(theirs);
            var selecting = snapshot.ActiveProfileId != baseline.ActiveProfileId && snapshot.ActiveProfileId == id;
            var editing = !JsonNode.DeepEquals(b, m);
            if (!editing && !selecting) continue;

            if ((b == null && t != null) ||
                (b != null && m != null && !CompatibleBinding(b, m)) ||
                (b != null && t != null && !CompatibleBinding(b, t)) ||
                (selecting && b != null && t == null))
                throw new ProfileConflictException(target, "the sign-in binding changed or is missing. Reload and reselect the intended profile.");
            if (!editing) continue;
            var merged = files.MergeProfile(b, m, t);
            if (merged == null) current.Profiles.Remove(id);
            else current.Profiles[id] = merged.Deserialize<AuthProfile>(Options)!;
        }

        if (snapshot.ActiveProfileId != baseline.ActiveProfileId)
        {
            // Removing the previously active record must preserve a selection made elsewhere.
            var implicitClear = snapshot.ActiveProfileId == null && baseline.ActiveProfileId is Guid removed
                && !snapshot.Profiles.ContainsKey(removed);
            if (current.ActiveProfileId == baseline.ActiveProfileId || !implicitClear)
            {
                if (current.ActiveProfileId != baseline.ActiveProfileId && current.ActiveProfileId != snapshot.ActiveProfileId)
                    throw new ProfileConflictException(target, "the active selection changed in another writer.");
                current.ActiveProfileId = snapshot.ActiveProfileId;
            }
        }
        Validate(current);
        cancellationToken.ThrowIfCancellationRequested();
        await files.WriteAsync(JsonSerializer.Serialize(current, Options), target, cancellationToken).ConfigureAwait(false);
        snapshot.Saved = true;
    }

    private static async Task<FileStream?> LockExistingSourceAsync(ProfileStore files, string source, CancellationToken ct)
    {
        try { return await files.AcquireFileLockAsync(source, ct, readExisting: true).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
    }

    // An ordinary snapshot edit may update presentation and defaults without proving a sign-in.
    // All other fields are binding evidence unless a specific equivalent representation is known.
    private static bool CompatibleBinding(JsonObject before, JsonObject after)
    {
        foreach (var field in before.Select(p => p.Key).Union(after.Select(p => p.Key)))
        {
            if (field is "index" or "name" or "environment" or "lastUsedAt" ||
                JsonNode.DeepEquals(before[field], after[field]))
                continue;
            if (field is "objectId" or "tenantId" or "applicationId" &&
                string.Equals(before[field]?.GetValue<string>(), after[field]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(before[field]?.GetValue<string>(), "D", out var oldId) && oldId != Guid.Empty &&
                Guid.TryParseExact(after[field]?.GetValue<string>(), "D", out var newId) && oldId == newId)
                continue;
            // MSAL may record a home ID after sign-in. Accept only the home account already
            // identified by this delegated profile. A guest's different home identity needs verification.
            if (field == "homeAccountId" && before[field] == null &&
                before["authMethod"]?.GetValue<string>() is "deviceCode" or "interactiveBrowser" or "usernamePassword" &&
                Guid.TryParseExact(before["objectId"]?.GetValue<string>(), "D", out var account) && account != Guid.Empty &&
                Guid.TryParseExact(before["tenantId"]?.GetValue<string>(), "D", out var tenant) && tenant != Guid.Empty &&
                string.Equals(after[field]?.GetValue<string>(), $"{account:D}.{tenant:D}", StringComparison.OrdinalIgnoreCase))
                continue;
            return false;
        }
        return true;
    }

    private static JsonObject? AsObject(AuthProfile? profile) =>
        profile == null ? null : JsonSerializer.SerializeToNode(profile, Options)!.AsObject();

    private static void CheckSourcePath(string source, string target)
    {
        if (string.Equals(source, target, PathComparison) || string.Equals(source, target + ".lock", PathComparison))
            throw new ArgumentException("Source and destination must use separate files.", nameof(source));
    }

    private static void CheckDestination(string path)
    {
        if (string.Equals(Path.GetFileName(path), ProfilePaths.ProfilesFileName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a separate destination for the durable profile store.");
    }

    private static string Destination(ProfileStore files)
    {
        var target = files.ResolveTarget();
        CheckDestination(target);
        return target;
    }

    private static DurableProfileDocument Empty(bool imported) =>
        new() { Version = Version, StoreId = Guid.NewGuid(), Imported = imported, Profiles = new() };

    private static DurableProfileDocument ImportDocument(byte[] bytes)
    {
        var recognized = ProfileStore.Recognize(bytes);
        if (recognized.IsV1 || recognized.Collection == null || recognized.Failure != null)
            throw new InvalidDataException("Expected indexed legacy profile metadata. The source was preserved.");
        var collection = recognized.Collection;
        using var json = JsonDocument.Parse(recognized.Text!);
        if (json.RootElement.TryGetProperty("profiles", out var records) &&
            records.EnumerateArray().Any(record => !record.TryGetProperty("authMethod", out _)))
            throw new InvalidDataException("Legacy profile has no authentication method.");
        // Recognize preserves creation-time compatibility for records that predate that field.
        // The strict second decode refuses fields that projecting to AuthProfile would silently drop.
        _ = JsonSerializer.Deserialize<ProfileCollection>(recognized.Text!, Options);
        if (collection.Version != ProfileStore.CurrentVersion)
            throw new InvalidDataException("Unsupported legacy profile version.");
        var document = Empty(imported: true);
        foreach (var profile in collection.Profiles)
            document.Profiles.Add(Guid.NewGuid(), profile);
        Validate(document);

        Guid? fromIndex = null;
        Guid? fromName = null;
        if (collection.ActiveProfileIndex is int index)
            fromIndex = document.Profiles.FirstOrDefault(pair => pair.Value.Index == index).Key;
        if (collection.ActiveProfileName is string name && !string.IsNullOrWhiteSpace(name))
            fromName = document.Profiles.FirstOrDefault(pair => string.Equals(pair.Value.Name, name, StringComparison.OrdinalIgnoreCase)).Key;
        if (fromIndex == Guid.Empty || fromName == Guid.Empty || fromName.HasValue && fromIndex.HasValue && fromName != fromIndex)
            throw new InvalidDataException("Legacy active selection is missing or contradictory.");
        document.ActiveProfileId = fromIndex ?? fromName;
        return document;
    }

    private static async Task<DurableProfileDocument> ReadAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        using var json = JsonDocument.Parse(bytes);
        if (ProfileStore.FindFault(json.RootElement) is JsonException invalid) throw invalid;
        var document = json.RootElement.Deserialize<DurableProfileDocument>(Options)
            ?? throw new InvalidDataException("Missing durable profile store.");
        Validate(document);
        var records = json.RootElement.GetProperty("profiles");
        foreach (var record in records.EnumerateObject())
        {
            if (!Guid.TryParseExact(record.Name, "D", out var id) || record.Name != id.ToString("D"))
                throw new InvalidDataException("Invalid profile ID representation.");
            if (!record.Value.TryGetProperty("createdAt", out _) || !record.Value.TryGetProperty("authMethod", out _)
                || !record.Value.TryGetProperty("cloud", out _))
                throw new InvalidDataException("Durable profile is missing required metadata.");
        }
        return document;
    }

    private static void Validate(DurableProfileDocument document)
    {
        if (document.Version != Version || document.StoreId == Guid.Empty || document.Profiles == null ||
            document.ActiveProfileId is Guid active && !document.Profiles.ContainsKey(active))
            throw new InvalidDataException("Invalid store version, identity or active selection.");
        var indices = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, profile) in document.Profiles)
        {
            if (id == Guid.Empty || profile == null || profile.Index <= 0 || !indices.Add(profile.Index) ||
                profile.Name != null && !names.Add(profile.Name) || !Enum.IsDefined(profile.Cloud))
                throw new InvalidDataException("Empty profile ID, ambiguous index/name, or invalid profile metadata.");
            profile.Validate();
            if (profile.Environment is { } environment &&
                (!Uri.TryCreate(environment.Url, UriKind.Absolute, out var url) ||
                 url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp ||
                 !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment)))
                throw new InvalidDataException("Invalid default environment URL.");
        }
    }

    private static async Task PublishNewAsync(string target, DurableProfileDocument document,
        Func<Task>? recheckSource, CancellationToken ct)
    {
        var text = JsonSerializer.Serialize(document, Options);
        var temporary = ProfileStore.WriteTemporaryFile(text, target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var reread = await ReadAsync(temporary, ct).ConfigureAwait(false);
            if (JsonSerializer.Serialize(reread, Options) != text)
                throw new InvalidDataException("Staged profile metadata differs from the import.");
            if (recheckSource != null) await recheckSource().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: false);
        }
        finally
        {
            ProfileStore.DeleteQuietly(temporary);
        }
    }
}
