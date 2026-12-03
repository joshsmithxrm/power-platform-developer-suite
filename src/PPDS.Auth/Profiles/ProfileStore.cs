using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace PPDS.Auth.Profiles;

/// <summary>
/// Manages persistent storage of authentication profiles.
/// </summary>
/// <remarks>
/// <para>Schema v2 notes:</para>
/// <list type="bullet">
/// <item><description>Profiles stored as array, not dictionary</description></item>
/// <item><description>Active profile tracked by name, not index</description></item>
/// <item><description>Secrets stored separately in SecureCredentialStore</description></item>
/// <item><description>A file positively identified as v1 is deleted (breaking change); a file that cannot be read is never deleted</description></item>
/// </list>
/// <para>
/// Several processes share the file (the CLI, the TUI, the daemon behind the VS Code extension, the MCP server), and a
/// long-lived one holds a store for hours (#1828). So:
/// </para>
/// <list type="bullet">
/// <item><description>Every load reads the file (under the cross-process lock) and returns the cached collection only
/// while the file still holds what it was read from, so a long-lived process sees a change another process saved.</description></item>
/// <item><description>A save re-reads the file under the cross-process lock and applies to it only what the caller changed
/// since it loaded the collection (top-level fields one by one, profiles by index and, within a profile, field by field,
/// with the sign-in identity fields taken together), so a change another process saved meanwhile is kept.
/// <see cref="UpdateProfileAsync"/> changes the freshly read profile.</description></item>
/// <item><description>The file is written to a temporary file in the same folder and moved over the old one, so a reader
/// sees the old or the new file, never part of one (#2001).</description></item>
/// <item><description>A file that cannot be read (empty, cut short, not valid JSON, not the profile format) fails every load
/// and every change with <see cref="ProfilesFileException"/> and stays on disk unchanged (#2001).</description></item>
/// </list>
/// <para>
/// The cross-process lock is an exclusive lock on the sibling file <c>profiles.json.lock</c> (a sharing lock on Windows,
/// an advisory <c>flock</c> on Linux and macOS), held for one read or one read-merge-write (milliseconds), never across a
/// sign-in or a network call. When a process dies holding it, the operating system closes its handle and the lock is
/// released at once; the lock file itself stays. A caller that cannot get it within ten seconds gets a
/// <see cref="TimeoutException"/> and nothing is read or written. The lock does not hold where .NET file locking is turned
/// off (<c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>), on a network share that does not enforce the advisory lock, or across
/// machines that sync the folder.
/// </para>
/// </remarks>
public sealed class ProfileStore : IDisposable
{
    /// <summary>
    /// Current schema version.
    /// </summary>
    public const int CurrentVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>
    /// The fields of a profile that together say who signs in and how. A save takes all of them from the caller when
    /// the caller changed any of them, else all of them from the file, so a profile never mixes two identities.
    /// </summary>
    private static readonly HashSet<string> IdentityFields = new(StringComparer.Ordinal)
    {
        "authMethod", "cloud", "tenantId", "username", "objectId", "applicationId", "certificatePath",
        "certificateThumbprint", "certificateStoreName", "certificateStoreLocation", "puid", "homeAccountId", "authority"
    };

    /// <summary>Re-reads of a file that cannot be parsed, for a writer that does not take the lock (an older PPDS version writing in place).</summary>
    private const int UnreadableRetries = 3;

    private static readonly TimeSpan UnreadableRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly string _filePath;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// For each collection this store handed out or saved: the collection as it was then (serialized), the base a later
    /// save compares the caller's collection with to find what the caller changed.
    /// </summary>
    private readonly ConditionalWeakTable<ProfileCollection, string> _baselines = new();

    private ProfileCollection? _cachedCollection;

    /// <summary>The file's text when <see cref="_cachedCollection"/> was read or written; null when there was no file.</summary>
    private string? _cachedText;

    private bool _disposed;

    /// <summary>
    /// Creates a new profile store using the default path.
    /// </summary>
    /// <param name="logger">Optional logger for diagnostics.</param>
    public ProfileStore(ILogger? logger = null) : this(ProfilePaths.ProfilesFile, logger)
    {
    }

    /// <summary>
    /// Creates a new profile store using a custom path.
    /// </summary>
    /// <param name="filePath">The path to the profiles file.</param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    public ProfileStore(string filePath, ILogger? logger = null)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _logger = logger;
    }

    /// <summary>
    /// Gets the path to the profiles file.
    /// </summary>
    public string FilePath => _filePath;

    /// <summary>The cross-process lock file: the profiles file's path with <c>.lock</c> appended.</summary>
    internal string LockFilePath => _filePath + ".lock";

    /// <summary>How long to wait for the cross-process lock, and for a replace Windows refuses for a moment (tests shorten it).</summary>
    internal TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Loads the profile collection from disk.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The profile collection.</returns>
    /// <remarks>
    /// Reads the file every time. While the file still holds what the cached collection was read from, the cached
    /// collection is returned; otherwise the file is parsed again. If a v1 profile file is detected, it is deleted and an
    /// empty collection is returned.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; it is left unchanged.</exception>
    public async Task<ProfileCollection> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!DirectoryExists())
                return Loaded(FileRead.Missing);

            using var fileLock = await AcquireFileLockAsync(cancellationToken).ConfigureAwait(false);
            var current = await ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
            return Loaded(current);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Loads the profile collection from disk (synchronous).
    /// </summary>
    /// <returns>The profile collection.</returns>
    /// <remarks>
    /// As <see cref="LoadAsync"/>. If a v1 profile file is detected, it is deleted and an empty collection is returned.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; it is left unchanged.</exception>
    public ProfileCollection Load()
    {
        _lock.Wait();
        try
        {
            if (!DirectoryExists())
                return Loaded(FileRead.Missing);

            using var fileLock = AcquireFileLock();
            return Loaded(ReadCurrent());
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Saves the profile collection to disk.
    /// </summary>
    /// <param name="collection">The collection to save.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>
    /// For a collection this store loaded or saved, only what the caller changed since then is written, onto the file as
    /// it is now, so a change another process saved meanwhile is kept. A field both changed takes the caller's value; a
    /// profile deleted on either side stays deleted; a profile the caller added under an index another process also used
    /// meanwhile gets the next free index (and stays active if the caller made it active). Any other collection (one the
    /// caller built) replaces the file's content.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; nothing is written.</exception>
    public async Task SaveAsync(ProfileCollection collection, CancellationToken cancellationToken = default)
    {
        if (collection == null)
            throw new ArgumentNullException(nameof(collection));

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(cancellationToken).ConfigureAwait(false);
            var current = await ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
            var plan = PlanSave(collection, current);
            await WriteAsync(plan.Text, cancellationToken).ConfigureAwait(false);
            Saved(collection, plan);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Saves the profile collection to disk (synchronous).
    /// </summary>
    /// <param name="collection">The collection to save.</param>
    /// <remarks>As <see cref="SaveAsync"/>.</remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; nothing is written.</exception>
    public void Save(ProfileCollection collection)
    {
        if (collection == null)
            throw new ArgumentNullException(nameof(collection));

        _lock.Wait();
        try
        {
            using var fileLock = AcquireFileLock();
            var plan = PlanSave(collection, ReadCurrent());
            Write(plan.Text);
            Saved(collection, plan);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Updates a specific profile using an update action.
    /// </summary>
    /// <param name="profileNameOrIndex">The name or index (including bracket notation like "[1]") of the profile to update.</param>
    /// <param name="updateAction">Action to apply to the profile. It runs under the cross-process lock, so it must not sign in or call the network.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the profile was found and updated, false otherwise.</returns>
    /// <remarks>
    /// Re-reads the file under the cross-process lock and applies <paramref name="updateAction"/> to the profile as it is
    /// on disk, so the rest of the file is written back as it is now, not from a cached copy.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; nothing is written.</exception>
    public async Task<bool> UpdateProfileAsync(
        string profileNameOrIndex,
        Action<AuthProfile> updateAction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!DirectoryExists())
                return false;

            using var fileLock = await AcquireFileLockAsync(cancellationToken).ConfigureAwait(false);
            var current = await ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (current.Failure != null || current.IsV1 || current.Text == null)
            {
                Loaded(current); // throws for a file that cannot be read; deletes a v1 file
                return false;
            }

            // The collection just parsed from the file, never the cached one (a caller may have changed that in memory).
            var fresh = current.Collection!;

            // Use GetByNameOrIndex to support both names and bracket notation like "[1]"
            var profile = fresh.GetByNameOrIndex(profileNameOrIndex);
            if (profile == null)
            {
                return false;
            }

            updateAction(profile);
            fresh.Version = CurrentVersion;
            var text = Serialize(fresh);
            await WriteAsync(text, cancellationToken).ConfigureAwait(false);
            Remember(fresh, text, text);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Deletes the profile storage file and clears the cache.
    /// </summary>
    public void Delete()
    {
        _lock.Wait();
        try
        {
            if (DirectoryExists())
            {
                using var fileLock = AcquireFileLock();
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
            }

            _cachedCollection = null;
            _cachedText = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Clears the cached collection, forcing a reload on next access.
    /// </summary>
    public void ClearCache()
    {
        _lock.Wait();
        try
        {
            _cachedCollection = null;
            _cachedText = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    // ---- loading ------------------------------------------------------------------------------------------------------

    /// <summary>What one read of the file found.</summary>
    private sealed class FileRead
    {
        public static readonly FileRead Missing = new(null, null, false, null);

        public FileRead(string? text, ProfileCollection? collection, bool isV1, JsonException? failure)
        {
            Text = text;
            Collection = collection;
            IsV1 = isV1;
            Failure = failure;
        }

        /// <summary>The file's text; null when there is no file.</summary>
        public string? Text { get; }

        /// <summary>The parsed collection; null when there is no file, it is v1, or it cannot be read.</summary>
        public ProfileCollection? Collection { get; }

        /// <summary>The file parses and is positively identified as the old v1 format.</summary>
        public bool IsV1 { get; }

        /// <summary>Why the file cannot be read; null when it can.</summary>
        public JsonException? Failure { get; }
    }

    /// <summary>The collection a load returns for what the file holds now. The caller holds both locks.</summary>
    private ProfileCollection Loaded(FileRead current)
    {
        if (current.Failure != null)
            throw ProfilesFileException.From(_filePath, current.Text ?? string.Empty, current.Failure);

        if (_cachedCollection != null && string.Equals(_cachedText, current.Text, StringComparison.Ordinal))
            return _cachedCollection;

        if (current.IsV1)
        {
            HandleV1Migration();
            var empty = new ProfileCollection();
            Remember(empty, null, Serialize(empty));
            return empty;
        }

        var collection = current.Collection ?? new ProfileCollection();
        Remember(collection, current.Text, Serialize(collection));
        return collection;
    }

    /// <summary>Caches <paramref name="collection"/> as the file's content <paramref name="fileText"/> and records its base.</summary>
    private void Remember(ProfileCollection collection, string? fileText, string baseline)
    {
        _cachedCollection = collection;
        _cachedText = fileText;
        _baselines.AddOrUpdate(collection, baseline);
    }

    private async Task<FileRead> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var read = ReadOnce();
            if (read.Failure == null || attempt >= UnreadableRetries)
                return read;
            await Task.Delay(UnreadableRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private FileRead ReadCurrent()
    {
        for (var attempt = 0; ; attempt++)
        {
            var read = ReadOnce();
            if (read.Failure == null || attempt >= UnreadableRetries)
                return read;
            Thread.Sleep(UnreadableRetryDelay);
        }
    }

    /// <summary>
    /// Reads and parses the file once. The file is opened with <see cref="FileShare.Delete"/> as well, so a reader never
    /// stops another process from moving a new file over it.
    /// </summary>
    private FileRead ReadOnce()
    {
        string text;
        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileRead.Missing;
        }

        try
        {
            using (var document = JsonDocument.Parse(text))
            {
                if (IsV1Schema(document.RootElement))
                    return new FileRead(text, null, true, null);
            }

            var collection = JsonSerializer.Deserialize<ProfileCollection>(text, JsonOptions) ?? new ProfileCollection();
            return new FileRead(text, collection, false, null);
        }
        catch (JsonException ex)
        {
            // Empty, cut short, not JSON, or not the profile format: never taken for v1, never deleted (#2001).
            return new FileRead(text, null, false, ex);
        }
    }

    /// <summary>
    /// Checks whether a parsed file is positively the v1 schema (dictionary-based profiles). Only an object can be.
    /// </summary>
    private static bool IsV1Schema(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        // v1 has "activeIndex" property, v2 has "activeProfile"
        if (root.TryGetProperty("activeIndex", out _))
        {
            return true;
        }

        // v1 has version = 1
        if (root.TryGetProperty("version", out var versionElement) &&
            versionElement.ValueKind == JsonValueKind.Number &&
            versionElement.TryGetInt32(out var version) && version == 1)
        {
            return true;
        }

        // v1 profiles is an object (dictionary), v2 profiles is an array
        return root.TryGetProperty("profiles", out var profilesElement) &&
            profilesElement.ValueKind == JsonValueKind.Object;
    }

    /// <summary>
    /// Handles migration from v1 by deleting the old file. The caller holds the cross-process lock, and the file was read
    /// under it, so the file deleted is the v1 file that was read.
    /// </summary>
    /// <remarks>
    /// Pre-release breaking change: v1 profiles are simply deleted.
    /// Users must re-authenticate with v2.
    /// </remarks>
    private void HandleV1Migration()
    {
        _logger?.LogWarning(
            "Detected v1 profile schema at '{FilePath}'. " +
            "This version requires schema v2. The old profile file will be deleted. " +
            "Please re-authenticate with 'ppds auth create'.",
            _filePath);

        try
        {
            File.Delete(_filePath);
            _logger?.LogInformation("Deleted v1 profile file: {FilePath}", _filePath);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to delete v1 profile file: {FilePath}", _filePath);
            throw new InvalidOperationException(
                $"Failed to migrate from v1 profile schema. Please manually delete '{_filePath}' and re-authenticate.",
                ex);
        }
    }

    // ---- saving -------------------------------------------------------------------------------------------------------

    /// <summary>What a save writes.</summary>
    private readonly record struct SavePlan(string Text, string CallerText, bool IsCallerCollection);

    /// <summary>
    /// Works out the file's new content from the caller's collection and the file as it is now. The caller holds both locks.
    /// </summary>
    private SavePlan PlanSave(ProfileCollection collection, FileRead current)
    {
        if (current.Failure != null)
            throw ProfilesFileException.From(_filePath, current.Text ?? string.Empty, current.Failure);

        if (current.IsV1)
        {
            _logger?.LogWarning("Replacing v1 profile schema at '{FilePath}' with schema v2.", _filePath);
        }

        // Ensure version is set correctly
        collection.Version = CurrentVersion;

        if (!_baselines.TryGetValue(collection, out var baselineText))
        {
            // Not a collection this store handed out: the caller means it as the whole content.
            var whole = Serialize(collection);
            return new SavePlan(whole, whole, true);
        }

        var theirs = ToObject(Serialize(current.Collection ?? new ProfileCollection()));
        var baseline = ToObject(baselineText);
        RenumberConflictingAdds(collection, baseline, theirs);

        var callerText = Serialize(collection);
        var mine = ToObject(callerText);
        var merged = MergeCollection(baseline, mine, theirs);
        return JsonNode.DeepEquals(merged, mine)
            ? new SavePlan(callerText, callerText, true)
            : new SavePlan(merged.ToJsonString(JsonOptions), callerText, false);
    }

    /// <summary>Records a finished save: the caller's collection is now its own base, and the cache follows the file.</summary>
    private void Saved(ProfileCollection collection, SavePlan plan)
    {
        _baselines.AddOrUpdate(collection, plan.CallerText);
        if (plan.IsCallerCollection)
        {
            _cachedCollection = collection;
            _cachedText = plan.Text;
        }
        else
        {
            // The file also holds changes the caller's collection does not; the next load parses it.
            _cachedCollection = null;
            _cachedText = null;
        }
    }

    /// <summary>
    /// A profile the caller added under an index that another process also used for a different profile meanwhile gets
    /// the next free index, so neither is lost; the active index follows it.
    /// </summary>
    private static void RenumberConflictingAdds(ProfileCollection collection, JsonObject baseline, JsonObject theirs)
    {
        var theirProfiles = ProfilesByIndex(theirs);
        if (theirProfiles == null || theirProfiles.Count == 0 || collection.Profiles.Count == 0)
            return;

        var baseIndexes = ProfilesByIndex(baseline)?.Keys.ToHashSet() ?? new HashSet<int>();
        var next = Math.Max(collection.Profiles.Max(p => p.Index), theirProfiles.Keys.Max()) + 1;
        foreach (var profile in collection.Profiles)
        {
            if (baseIndexes.Contains(profile.Index) || !theirProfiles.TryGetValue(profile.Index, out var theirProfile))
                continue;
            if (JsonNode.DeepEquals(ToObject(Serialize(profile)), theirProfile))
                continue;

            var old = profile.Index;
            profile.Index = next++;
            if (collection.ActiveProfileIndex == old)
                collection.ActiveProfileIndex = profile.Index;
        }
    }

    /// <summary>Top-level fields one by one; the profiles list by index (<see cref="MergeProfiles"/>).</summary>
    private static JsonObject MergeCollection(JsonObject baseline, JsonObject mine, JsonObject theirs)
    {
        var result = new JsonObject();
        foreach (var key in Keys(mine, theirs, baseline))
        {
            var value = key == "profiles"
                ? MergeProfiles(baseline[key], mine[key], theirs[key])
                : Pick(baseline[key], mine[key], theirs[key]);
            if (value != null)
                result[key] = value.DeepClone();
        }

        return result;
    }

    /// <summary>
    /// Profiles matched by index: one the caller did not change is taken as the file has it now (including deleted or
    /// added there); one deleted on either side stays deleted; one changed on both sides is merged field by field.
    /// </summary>
    private static JsonNode? MergeProfiles(JsonNode? baseline, JsonNode? mine, JsonNode? theirs)
    {
        var baseProfiles = ProfilesByIndex(baseline);
        var myProfiles = ProfilesByIndex(mine);
        var theirProfiles = ProfilesByIndex(theirs);
        if (baseProfiles == null || myProfiles == null || theirProfiles == null)
            return Pick(baseline, mine, theirs); // not a list keyed by distinct indexes: the whole list as one value

        var result = new JsonArray();
        foreach (var index in myProfiles.Keys.Concat(theirProfiles.Keys.Where(k => !myProfiles.ContainsKey(k))))
        {
            baseProfiles.TryGetValue(index, out var b);
            myProfiles.TryGetValue(index, out var m);
            theirProfiles.TryGetValue(index, out var t);
            var merged = MergeProfile(b, m, t);
            if (merged != null)
                result.Add(merged.DeepClone());
        }

        return result;
    }

    private static JsonNode? MergeProfile(JsonObject? baseline, JsonObject? mine, JsonObject? theirs)
    {
        if (baseline == null)
            return mine ?? theirs; // added on one side (an add on both under one index was renumbered before)
        if (mine == null || theirs == null)
            return null; // deleted on either side

        var callerChangedIdentity = IdentityFields.Any(f => !JsonNode.DeepEquals(baseline[f], mine[f]));
        var result = new JsonObject();
        foreach (var key in Keys(mine, theirs, baseline))
        {
            var value = IdentityFields.Contains(key)
                ? (callerChangedIdentity ? mine[key] : theirs[key])
                : Pick(baseline[key], mine[key], theirs[key]);
            if (value != null)
                result[key] = value.DeepClone();
        }

        return result;
    }

    /// <summary>The caller's value where the caller changed it, else the file's value now. A missing field is null.</summary>
    private static JsonNode? Pick(JsonNode? baseline, JsonNode? mine, JsonNode? theirs)
        => JsonNode.DeepEquals(baseline, mine) ? theirs : mine;

    /// <summary>The profiles of a collection by index, in file order; null when it is not a list of objects with distinct indexes.</summary>
    private static Dictionary<int, JsonObject>? ProfilesByIndex(JsonNode? collectionOrList)
    {
        var list = collectionOrList is JsonObject collection ? collection["profiles"] : collectionOrList;
        if (list == null)
            return new Dictionary<int, JsonObject>();
        if (list is not JsonArray array)
            return null;

        var result = new Dictionary<int, JsonObject>();
        foreach (var item in array)
        {
            if (item is not JsonObject profile
                || profile["index"] is not JsonValue indexValue
                || !indexValue.TryGetValue<int>(out var index)
                || !result.TryAdd(index, profile))
                return null;
        }

        return result;
    }

    private static IEnumerable<string> Keys(JsonObject first, JsonObject second, JsonObject third)
        => first.Select(p => p.Key).Concat(second.Select(p => p.Key)).Concat(third.Select(p => p.Key))
            .Distinct(StringComparer.Ordinal);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static JsonObject ToObject(string json) => JsonNode.Parse(json)!.AsObject();

    // ---- file access --------------------------------------------------------------------------------------------------

    private string DirectoryPath => Path.GetDirectoryName(Path.GetFullPath(_filePath))!;

    private bool DirectoryExists() => Directory.Exists(DirectoryPath);

    /// <summary>
    /// Takes the cross-process lock: opens <see cref="LockFilePath"/> exclusively, retrying with a short back-off until
    /// <see cref="LockTimeout"/>. Disposing the returned stream releases it. The caller holds <see cref="_lock"/>
    /// (always taken first, so the two locks are never taken in the other order). The lock is not fair: a waiter polls
    /// (5 ms doubling to 25 ms), so a process that saved without pause could keep another waiting; PPDS processes save
    /// once per user action.
    /// </summary>
    private async Task<FileStream> AcquireFileLockAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(5);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = TryOpenFileLock(started, out var timedOut);
            if (stream != null)
                return stream;
            if (timedOut != null)
                throw timedOut;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 25));
        }
    }

    /// <summary>As <see cref="AcquireFileLockAsync"/>, for the synchronous members.</summary>
    private FileStream AcquireFileLock()
    {
        var started = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(5);
        while (true)
        {
            var stream = TryOpenFileLock(started, out var timedOut);
            if (stream != null)
                return stream;
            if (timedOut != null)
                throw timedOut;
            Thread.Sleep(delay);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 25));
        }
    }

    private FileStream? TryOpenFileLock(Stopwatch started, out TimeoutException? timedOut)
    {
        timedOut = null;
        Directory.CreateDirectory(DirectoryPath);
        try
        {
            return new FileStream(LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.None);
        }
        catch (IOException ex) when (ex is not (DirectoryNotFoundException or FileNotFoundException or PathTooLongException))
        {
            // Another process (or another store instance) holds the lock.
            if (started.Elapsed >= LockTimeout)
            {
                timedOut = new TimeoutException(
                    $"Another PPDS process has held the profiles lock ({LockFilePath}) for more than " +
                    $"{LockTimeout.TotalSeconds:0.#} seconds, so the profiles were not read or changed. " +
                    "Try again when the other command has finished.", ex);
            }

            return null;
        }
    }

    private async Task WriteAsync(string text, CancellationToken cancellationToken)
    {
        var temp = WriteTemporaryFile(text);
        try
        {
            var started = Stopwatch.StartNew();
            while (!TryReplace(temp, started))
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    private void Write(string text)
    {
        var temp = WriteTemporaryFile(text);
        try
        {
            var started = Stopwatch.StartNew();
            while (!TryReplace(temp, started))
                Thread.Sleep(TimeSpan.FromMilliseconds(20));
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a new temporary file beside the profiles file, flushed to disk, with the
    /// profiles file's permissions on Linux and macOS.
    /// </summary>
    private string WriteTemporaryFile(string text)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temp = Path.Combine(DirectoryPath, $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(text);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        if (!OperatingSystem.IsWindows() && File.Exists(_filePath))
        {
            try
            {
                File.SetUnixFileMode(temp, File.GetUnixFileMode(_filePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file keeps the default permissions for new files, as a first save does.
            }
        }

        return temp;
    }

    /// <summary>
    /// Moves the temporary file over the profiles file: an atomic rename on Linux and macOS, MoveFileEx with replace on
    /// Windows. On Windows a program outside PPDS that has the file open without delete sharing (an editor, a virus
    /// scanner, an older PPDS version reading it) makes the move fail for a moment, so the caller retries within
    /// <see cref="LockTimeout"/>; after that the last failure is thrown and the file is unchanged.
    /// </summary>
    private bool TryReplace(string temp, Stopwatch started)
    {
        try
        {
            File.Move(temp, _filePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && started.Elapsed < LockTimeout)
        {
            return false;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover temporary file is never read and does no harm.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;

        _lock.Dispose();
        _disposed = true;
    }
}
