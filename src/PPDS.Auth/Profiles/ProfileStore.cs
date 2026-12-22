using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PPDS.Internal;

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
/// <item><description>Every load reads the file and returns the cached collection only while the file still holds what it
/// was read from, so a long-lived process sees a change another process saved. A load takes no lock (saves replace the
/// file whole, so a reader sees the old or the new file), except to delete a v1 file.</description></item>
/// <item><description>A save re-reads the file under the cross-process lock and applies to it only what the caller changed
/// since it loaded the collection (top-level fields one by one, the active profile's index and name together, profiles by
/// index and, within a profile, field by field, with the sign-in identity fields taken together), so a change another
/// process saved meanwhile is kept.</description></item>
/// <item><description>Indexes are reused, so a profile is the same profile across a re-read only when its index, its
/// creation time and its sign-in identity (apart from the cached account fields) still match. A save that changes or
/// selects a profile that another process has meanwhile deleted or replaced by another profile, or deletes one it
/// replaced, is refused with <see cref="ProfileConflictException"/> and writes nothing (a profile both deleted stays
/// deleted); so is a save that deletes the profile another process made active meanwhile, or that would leave two
/// profiles with one name. <see cref="UpdateProfileAsync(AuthProfile, Action{AuthProfile}, CancellationToken)"/>
/// changes the freshly read profile only when it is still the profile the caller holds.</description></item>
/// <item><description>A delete or a rename needs more than the same profile. It is refused in the same way when the name,
/// the creation time or any sign-in field, the cached account fields included, differs from what the caller loaded. A
/// change of another field, such as the environment, does not stop it.</description></item>
/// <item><description>A profile the caller itself replaced by another one under the same index is written exactly as the
/// caller has it and takes nothing, such as an environment, from the profile it replaced.</description></item>
/// <item><description>A change that fails or is canceled drops the cached collection, so the next load returns what the
/// file holds and never the caller's unsaved edits. The caller can still retry with its own collection.</description></item>
/// <item><description>The file is written to a temporary file in the same folder and moved over the old one, so a reader
/// sees the old or the new file, never part of one (#2001).</description></item>
/// <item><description>A file that cannot be read (empty, cut short, not valid JSON, not the profile format, a field given
/// twice in one object, or bytes or escapes that are not valid text) fails every load and every change, <see cref="Delete"/> included, with <see cref="ProfilesFileException"/> and stays on disk unchanged
/// (#2001).</description></item>
/// <item><description>A file in which two profiles have one index can still be loaded, but a change cannot tell them apart.
/// Every change of a loaded or freshly read profile then fails with <see cref="ProfilesFileException"/> and writes
/// nothing, and no save writes two profiles with one index.</description></item>
/// <item><description>A rename of the active profile also changes the name the file records as active, unless another
/// process has selected a different profile meanwhile.</description></item>
/// <item><description>When the profiles file is a symbolic link, the lock file sits beside the file it finally points at,
/// so a store opened through the link and a store opened on the file itself take the same lock. A link that cannot be
/// followed fails the change and nothing is written.</description></item>
/// </list>
/// <para>
/// The cross-process lock is an exclusive lock on the sibling file <c>profiles.json.lock</c> (a sharing lock on Windows,
/// an advisory <c>flock</c> on Linux and macOS), held for one read-merge-write (milliseconds), never across a
/// sign-in or a network call. When a process dies holding it, the operating system closes its handle and the lock is
/// released at once; the lock file itself stays. A caller that cannot get it within ten seconds gets a
/// <see cref="ProfileStoreLockException"/> (code <c>Profile.Locked</c>) and nothing is read or written. The lock does not hold where .NET file locking is turned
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
    /// the caller changed any of them, else all of them from the file, so a profile never mixes two identities; when
    /// both sides changed them differently the save is refused.
    /// </summary>
    private static readonly HashSet<string> IdentityFields = new(StringComparer.Ordinal)
    {
        "authMethod", "cloud", "tenantId", "username", "objectId", "applicationId", "certificatePath",
        "certificateThumbprint", "certificateStoreName", "certificateStoreLocation", "puid", "homeAccountId", "authority"
    };

    /// <summary>
    /// The identity fields that sign-in fills in or refreshes on an existing profile (the cached account); they do not
    /// tell one profile from another.
    /// </summary>
    private static readonly HashSet<string> CachedAccountFields = new(StringComparer.Ordinal) { "homeAccountId", "puid" };

    private const string ActiveIndexField = "activeProfileIndex";

    private const string ActiveNameField = "activeProfile";

    /// <summary>Re-reads of a file that cannot be parsed, for a writer that does not take the lock (an older PPDS version writing in place).</summary>
    private const int UnreadableRetries = 3;

    private static readonly TimeSpan UnreadableRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>The most links followed from the profiles file to its target (the limit Linux uses).</summary>
    private const int MaxFollowedLinks = 40;

    /// <summary>
    /// For each profile a store handed out or saved, the serialized collection it was part of then. A sign-in changes the
    /// cached account on the caller's profile before it calls the store, so only this tells what the caller had read.
    /// Shared by all stores, because a profile loaded from one store may be updated through another on the same file.
    /// </summary>
    private static readonly ConditionalWeakTable<AuthProfile, string> ProfileBaselines = new();

    private readonly string _filePath;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// For each collection this store handed out or saved: the collection as it was then (serialized), the base a later
    /// save compares the caller's collection with to find what the caller changed.
    /// </summary>
    private readonly ConditionalWeakTable<ProfileCollection, string> _baselines = new();

    /// <summary>Guards <see cref="_cache"/> and <see cref="_evictions"/>, which a change touches before it waits for <see cref="_lock"/>.</summary>
    private readonly object _cacheGate = new();

    private CacheEntry? _cache;

    /// <summary>Counts evictions, so a finished save never caches a collection that a later change has evicted since.</summary>
    private long _evictions;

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

    /// <summary>
    /// The cross-process lock file: the profiles file's path with <c>.lock</c> appended. When that path is a symbolic
    /// link, the lock is taken beside the link's final target instead (<see cref="ResolveTarget"/>).
    /// </summary>
    internal string LockFilePath => _filePath + ".lock";

    /// <summary>How long to wait for the cross-process lock, and for a replace Windows refuses for a moment (tests shorten it).</summary>
    internal TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Loads the profile collection from disk.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The profile collection.</returns>
    /// <remarks>
    /// Reads the file every time, without the cross-process lock (so a read works in a folder it cannot write). While the
    /// file still holds what the cached collection was read from, the cached collection is returned; otherwise the file is
    /// parsed again. If a v1 profile file is detected, it is deleted (under the lock, after reading it again) and an empty
    /// collection is returned.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; it is left unchanged.</exception>
    public async Task<ProfileCollection> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadCurrentAsync(_filePath, cancellationToken).ConfigureAwait(false);
            if (!current.IsV1)
                return Loaded(current);

            var target = ResolveTarget();
            using var fileLock = await AcquireFileLockAsync(target, cancellationToken).ConfigureAwait(false);
            return Loaded(await ReadCurrentAsync(target, cancellationToken).ConfigureAwait(false));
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
            var current = ReadCurrent(_filePath);
            if (!current.IsV1)
                return Loaded(current);

            var target = ResolveTarget();
            using var fileLock = AcquireFileLock(target);
            return Loaded(ReadCurrent(target));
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
    /// profile the caller did not change and another process deleted stays deleted; a profile the caller added under an
    /// index another process also used meanwhile gets the next free index (and stays active if the caller made it active).
    /// Any other collection (one the caller built) replaces the file's content.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read; nothing is written. Also when two
    /// profiles in it have one index, unless the caller built the collection itself.</exception>
    /// <exception cref="ProfileConflictException">The caller changed or selected a profile that another process has
    /// since deleted or replaced by another profile, or deleted one it replaced; both changed a profile's sign-in
    /// identity; the caller deleted the profile another process made active meanwhile; or the save would leave two
    /// profiles with one name. Also when the caller deleted or renamed a profile whose name or sign-in fields another
    /// process has since changed, or when two profiles in the caller's collection have one index. Nothing is
    /// written.</exception>
    public async Task SaveAsync(ProfileCollection collection, CancellationToken cancellationToken = default)
    {
        var eviction = Evict();
        if (collection == null)
            throw new ArgumentNullException(nameof(collection));

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveTarget();
            using var fileLock = await AcquireFileLockAsync(target, cancellationToken).ConfigureAwait(false);
            var current = await ReadCurrentAsync(target, cancellationToken).ConfigureAwait(false);
            var plan = PlanSave(collection, current);
            await WriteAsync(plan.Text, target, cancellationToken).ConfigureAwait(false);
            Saved(collection, plan, eviction);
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
    /// <exception cref="ProfilesFileException">As <see cref="SaveAsync"/>; nothing is written.</exception>
    /// <exception cref="ProfileConflictException">As <see cref="SaveAsync"/>; nothing is written.</exception>
    public void Save(ProfileCollection collection)
    {
        var eviction = Evict();
        if (collection == null)
            throw new ArgumentNullException(nameof(collection));

        _lock.Wait();
        try
        {
            var target = ResolveTarget();
            using var fileLock = AcquireFileLock(target);
            var plan = PlanSave(collection, ReadCurrent(target));
            Write(plan.Text, target);
            Saved(collection, plan, eviction);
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
    /// <param name="updateAction">Action to apply to the profile. It runs under the cross-process lock, so it must not sign
    /// in, call the network, or use this store or another store on the same file (that waits for the lock it holds).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the profile was found and updated, false otherwise.</returns>
    /// <remarks>
    /// Re-reads the file under the cross-process lock and applies <paramref name="updateAction"/> to the profile as it is
    /// on disk, so the rest of the file is written back as it is now, not from a cached copy. The profile is found by
    /// name or index as the file has it now; to change only the profile the caller loaded, use
    /// <see cref="UpdateProfileAsync(AuthProfile, Action{AuthProfile}, CancellationToken)"/>.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read, or two profiles in it have one index;
    /// nothing is written.</exception>
    /// <exception cref="ProfileConflictException">The action gave the profile the index of another one; nothing is
    /// written.</exception>
    public Task<bool> UpdateProfileAsync(
        string profileNameOrIndex,
        Action<AuthProfile> updateAction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updateAction);
        return UpdateCoreAsync(fresh => fresh.GetByNameOrIndex(profileNameOrIndex), updateAction, null, cancellationToken);
    }

    /// <summary>
    /// Updates the profile the caller loaded, if the file still holds it.
    /// </summary>
    /// <param name="expected">The profile as the caller loaded it from this store (or another store on the same file).</param>
    /// <param name="updateAction">Action to apply to the profile as it is on disk. It runs under the cross-process lock, so
    /// it must not sign in, call the network, or use this store or another store on the same file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the profile was updated.</returns>
    /// <remarks>
    /// Re-reads the file under the cross-process lock and finds the profile at <paramref name="expected"/>'s index. It is
    /// changed only when it is still the same profile: the same creation time and the same sign-in identity, apart from
    /// the cached account fields (<c>homeAccountId</c>, <c>puid</c>) and fields one side has not filled in yet. Indexes
    /// are reused, so without this check a process holding an old copy could write one account's sign-in data onto
    /// another account's profile.
    /// <para>
    /// A <c>homeAccountId</c> that another process changed since the caller read the profile is kept, and the action's
    /// other changes are still saved. The action can fill in an empty one, or replace the one the caller had read. When
    /// it is not known what the caller had read (a copied profile, for example), an existing one is kept.
    /// </para>
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but cannot be read, or two profiles in it have one index;
    /// nothing is written.</exception>
    /// <exception cref="ProfileConflictException">The profile was deleted or replaced by another profile since the caller
    /// loaded it, or the action gave it the index of another one; nothing is written.</exception>
    public Task<bool> UpdateProfileAsync(
        AuthProfile expected,
        Action<AuthProfile> updateAction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(updateAction);

        var expectedNode = ToObject(Serialize(expected));
        var callerKnowsAccount = false;
        return UpdateCoreAsync(fresh =>
        {
            var profile = fresh.GetByIndex(expected.Index);
            if (profile == null || !SameProfile(expectedNode, ToObject(Serialize(profile))))
                throw Conflict($"the profile {Describe(expectedNode)} was deleted, or replaced by another profile.");
            return profile;
        }, profile =>
        {
            var onDisk = profile.HomeAccountId;
            updateAction(profile);
            if (string.Equals(onDisk, profile.HomeAccountId, StringComparison.Ordinal))
                callerKnowsAccount = string.Equals(onDisk, expected.HomeAccountId, StringComparison.Ordinal);
            else if (string.IsNullOrWhiteSpace(onDisk) || CallerReadAccount(expected, onDisk))
                callerKnowsAccount = true;
            else
                profile.HomeAccountId = onDisk; // another process saved a newer account since the caller read the profile
        }, text =>
        {
            // The caller's next sign-in on the same profile object starts from the account just saved.
            if (callerKnowsAccount)
                ProfileBaselines.AddOrUpdate(expected, text);
        }, cancellationToken);
    }

    /// <summary>
    /// Whether <paramref name="homeAccountId"/> is the one <paramref name="profile"/> had when a store handed it out or
    /// saved it. False when no store recorded that. The profile's own value is not used, as a sign-in may have changed it.
    /// </summary>
    private static bool CallerReadAccount(AuthProfile profile, string homeAccountId)
        => ProfileBaselines.TryGetValue(profile, out var text)
            && ProfilesByIndex(ToObject(text)) is { } profiles
            && profiles.TryGetValue(profile.Index, out var baseline)
            && string.Equals(baseline["homeAccountId"]?.ToString(), homeAccountId, StringComparison.Ordinal);

    /// <summary>
    /// Applies <paramref name="updateAction"/> to the profile <paramref name="find"/> picks from the file as it is now,
    /// then calls <paramref name="committed"/> with the text written.
    /// </summary>
    private async Task<bool> UpdateCoreAsync(
        Func<ProfileCollection, AuthProfile?> find,
        Action<AuthProfile> updateAction,
        Action<string>? committed,
        CancellationToken cancellationToken)
    {
        Evict();
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var target = ResolveTarget();
            if (!Directory.Exists(DirectoryOf(target)))
            {
                _ = find(new ProfileCollection()); // no file, no profile: the expected-profile form refuses here
                return false;
            }

            using var fileLock = await AcquireFileLockAsync(target, cancellationToken).ConfigureAwait(false);
            var current = await ReadCurrentAsync(target, cancellationToken).ConfigureAwait(false);
            if (current.Failure != null || current.IsV1 || current.Text == null)
            {
                Loaded(current); // throws for a file that cannot be read; deletes a v1 file
                _ = find(new ProfileCollection()); // no profiles: the expected-profile form refuses here
                return false;
            }

            // The collection just parsed from the file, never the cached one (a caller may have changed that in memory).
            var fresh = current.Collection!;
            var profile = find(fresh);
            if (profile == null)
            {
                return false;
            }

            RefuseNewerFile(current);
            RefuseAmbiguousFile(current);
            var before = ToObject(Serialize(fresh));
            updateAction(profile);
            RefuseRepeatedIndex(fresh);
            CarryActiveRename(fresh, before);
            fresh.Version = CurrentVersion;
            var text = Serialize(fresh);
            await WriteAsync(text, target, cancellationToken).ConfigureAwait(false);
            Remember(fresh, text, text);
            committed?.Invoke(text);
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
    /// <remarks>
    /// Only a file that is absent or holds profiles (v1 or v2) is deleted. When the path is a symbolic link, the link is
    /// removed and the file it points at stays.
    /// </remarks>
    /// <exception cref="ProfilesFileException">The file exists but is not a readable profiles file. It is left unchanged.</exception>
    public void Delete()
    {
        Evict();
        _lock.Wait();
        try
        {
            var target = ResolveTarget();
            using var fileLock = Directory.Exists(DirectoryOf(target)) ? AcquireFileLock(target) : null;
            ThrowIfUnreadable(ReadCurrent(target));
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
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
            Evict();
        }
        finally
        {
            _lock.Release();
        }
    }

    // ---- cache --------------------------------------------------------------------------------------------------------

    /// <summary>A collection and the file's text when it was read or written (null when there was no file).</summary>
    private sealed record CacheEntry(ProfileCollection Collection, string? Text);

    /// <summary>
    /// Drops the cached collection. Every change calls this first, before it waits or looks at its cancellation token,
    /// because the caller may have edited the cached collection and the change may fail.
    /// </summary>
    /// <returns>The eviction's number, for <see cref="Saved"/>.</returns>
    private long Evict()
    {
        lock (_cacheGate)
        {
            _cache = null;
            return ++_evictions;
        }
    }

    // ---- loading ------------------------------------------------------------------------------------------------------

    /// <summary>What one read of the file found.</summary>
    internal sealed class FileRead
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

    /// <summary>
    /// The collection a load returns for what the file holds now. The caller holds the in-process lock, and also the
    /// cross-process lock whenever the file read is v1 (deleting it) or the read is part of a change.
    /// </summary>
    private ProfileCollection Loaded(FileRead current)
    {
        ThrowIfUnreadable(current);

        lock (_cacheGate)
        {
            if (_cache != null && string.Equals(_cache.Text, current.Text, StringComparison.Ordinal))
                return _cache.Collection;
        }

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
        RecordBaseline(collection, collection.Profiles, baseline);
        lock (_cacheGate)
        {
            _cache = new CacheEntry(collection, fileText);
        }
    }

    private void RecordBaseline(ProfileCollection collection, IEnumerable<AuthProfile> profiles, string baseline)
    {
        _baselines.AddOrUpdate(collection, baseline);
        foreach (var profile in profiles)
            ProfileBaselines.AddOrUpdate(profile, baseline);
    }

    private void ThrowIfUnreadable(FileRead current)
    {
        if (current.Failure != null)
            throw ProfilesFileException.From(_filePath, current.Text ?? string.Empty, current.Failure);
    }

    private static async Task<FileRead> ReadCurrentAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var read = ReadOnce(path);
            if (read.Failure == null || attempt >= UnreadableRetries)
                return read;
            await Task.Delay(UnreadableRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static FileRead ReadCurrent(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            var read = ReadOnce(path);
            if (read.Failure == null || attempt >= UnreadableRetries)
                return read;
            Thread.Sleep(UnreadableRetryDelay);
        }
    }

    /// <summary>
    /// Reads and parses the file once. The file is opened with <see cref="FileShare.Delete"/> as well, so a reader never
    /// stops another process from moving a new file over it. A file that is there but cannot be opened (held by another
    /// program, or no permission) throws the I/O failure, so no change goes ahead without having read it.
    /// </summary>
    private static FileRead ReadOnce(string path)
    {
        using var content = new MemoryStream();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            stream.CopyTo(content);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileRead.Missing;
        }

        return Recognize(content.ToArray());
    }

    /// <summary>Works out from the file's bytes alone whether it is v1, the current format, or cannot be read.</summary>
    internal static FileRead Recognize(byte[] content)
    {
        var text = Decode(content, out var valid);
        try
        {
            using var document = JsonDocument.Parse(text);
            var fault = valid
                ? FindFault(document.RootElement)
                : new JsonException("The file holds bytes that are not valid text in its encoding.");
            if (fault == null && IsV1Schema(document.RootElement))
                return new FileRead(text, null, true, null);

            // Parsed before the fault is reported and the format is checked, because a failure here names the line.
            var collection = JsonSerializer.Deserialize<ProfileCollection>(text, JsonOptions);
            if (fault != null)
                return new FileRead(text, null, false, fault);
            if (collection == null || !IsCurrentSchema(document.RootElement))
                return new FileRead(text, null, false, new JsonException("The JSON is not in the profiles format."));

            FixMissingCreationTimes(document.RootElement, collection);
            return new FileRead(text, collection, false, null);
        }
        catch (JsonException ex)
        {
            // Empty, cut short, not JSON, or not the profile format: never taken for v1, never deleted (#2001).
            return new FileRead(text, null, false, ex);
        }
        catch (InvalidOperationException ex)
        {
            // System.Text.Json reports a name or text with a broken escape (half a surrogate pair) this way.
            return new FileRead(text, null, false, new JsonException("The JSON holds text that cannot be decoded.", ex));
        }
    }

    /// <summary>
    /// The file's text, in the encoding its byte order mark names, else UTF-8. When the bytes are not
    /// <paramref name="valid"/> in that encoding, the text has replacement characters and serves only to say what is wrong
    /// with the file. It must not be used as the file's content, because a save would then write the replacements.
    /// </summary>
    private static string Decode(byte[] content, out bool valid)
    {
        // UTF-32 comes first, as its little-endian mark starts with the one of UTF-16.
        (int MarkLength, Encoding Encoding) format = content switch
        {
            [0xFF, 0xFE, 0, 0, ..] => (4, new UTF32Encoding(bigEndian: false, byteOrderMark: true)),
            [0, 0, 0xFE, 0xFF, ..] => (4, new UTF32Encoding(bigEndian: true, byteOrderMark: true)),
            [0xFF, 0xFE, ..] => (2, Encoding.Unicode),
            [0xFE, 0xFF, ..] => (2, Encoding.BigEndianUnicode),
            [0xEF, 0xBB, 0xBF, ..] => (3, Encoding.UTF8),
            _ => (0, Encoding.UTF8),
        };

        var strict = (Encoding)format.Encoding.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        try
        {
            var text = strict.GetString(content, format.MarkLength, content.Length - format.MarkLength);
            valid = true;
            return text;
        }
        catch (DecoderFallbackException)
        {
            valid = false;
            return format.Encoding.GetString(content, format.MarkLength, content.Length - format.MarkLength);
        }
    }

    /// <summary>
    /// What makes valid JSON unsafe to read as profiles of any version, or null. Reading it would keep only one of two
    /// fields with the same name, and text with a broken escape has no value at all.
    /// </summary>
    private static JsonException? FindFault(JsonElement root)
    {
        try
        {
            return HasRepeatedFields(root) ? new JsonException("The JSON has a field twice in one object.") : null;
        }
        catch (InvalidOperationException ex)
        {
            return new JsonException("The JSON holds text that cannot be decoded.", ex);
        }
    }

    /// <summary>
    /// Whether an object at any depth has two fields with the same name, compared as decoded. Decodes every name and text,
    /// so it throws <see cref="InvalidOperationException"/> when one has a broken escape.
    /// </summary>
    private static bool HasRepeatedFields(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in element.EnumerateObject())
                {
                    if (!names.Add(field.Name) || HasRepeatedFields(field.Value))
                        return true;
                }

                return false;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (HasRepeatedFields(item))
                        return true;
                }

                return false;

            case JsonValueKind.String:
                _ = element.GetString();
                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// A profile written without <c>createdAt</c> (by hand) would otherwise get the time of each read, so the same
    /// profile would look like a new one on every read; it gets one fixed time instead (the Unix epoch).
    /// </summary>
    private static void FixMissingCreationTimes(JsonElement root, ProfileCollection collection)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("profiles", out var profiles)
            || profiles.ValueKind != JsonValueKind.Array
            || profiles.GetArrayLength() != collection.Profiles.Count)
            return;

        var position = 0;
        foreach (var element in profiles.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Object && !element.TryGetProperty("createdAt", out _))
                collection.Profiles[position].CreatedAt = DateTimeOffset.UnixEpoch;
            position++;
        }
    }

    /// <summary>
    /// Checks whether a parsed file without faults (<see cref="FindFault"/>) is positively the v1 schema, the only kind a
    /// load deletes. Every field in it must be one that v1 wrote, with its v1 type (version 1, a whole number as
    /// activeIndex, a dictionary of profiles by their index). Anything else, the active profile fields of v2 included, is
    /// read as v2, and fails as unreadable if it does not fit that either.
    /// </summary>
    private static bool IsV1Schema(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.EnumerateObject().All(f => f.Name is "version" or "activeIndex" or "profiles")
            || !root.TryGetProperty("profiles", out var profiles))
            return false;

        var hasVersion = root.TryGetProperty("version", out var version);
        if (hasVersion && !(IsWholeNumber(version, out var declared) && declared == 1))
            return false;

        var hasActiveIndex = root.TryGetProperty("activeIndex", out var activeIndex)
            && activeIndex.ValueKind != JsonValueKind.Null;
        if (hasActiveIndex && !IsWholeNumber(activeIndex, out _))
            return false;

        var marked = hasVersion || hasActiveIndex;
        return profiles.ValueKind switch
        {
            // A version or activeIndex does not make another tool's entries profiles, so every entry must be a v1 profile.
            // With neither of them, an empty dictionary shows nothing either.
            JsonValueKind.Object => (marked || profiles.EnumerateObject().Any())
                && profiles.EnumerateObject().All(p => IsV1Profile(p.Name, p.Value)),

            // v2 keeps its profiles in a list, so a v1 file can only have an empty one. Listed profiles are never deleted.
            JsonValueKind.Array => marked && profiles.GetArrayLength() == 0,
            _ => false,
        };
    }

    /// <summary>
    /// Whether a dictionary entry is a profile as v1 wrote it, under its own index and with no field v1 did not have. v1 is
    /// a closed format, so the names are listed here and do not follow <see cref="AuthProfile"/> when that changes. v1 left
    /// out a field without a value, so every field but the index may be absent. Values, secrets included, are not judged.
    /// </summary>
    private static bool IsV1Profile(string key, JsonElement profile)
        => HasIndex(profile)
            && profile.GetProperty("index").GetInt32().ToString(CultureInfo.InvariantCulture) == key
            && profile.EnumerateObject().All(f => f.Name switch
            {
                "index" => true,
                "name" or "tenantId" or "username" or "objectId" or "password" or "applicationId" or "clientSecret"
                    or "certificatePath" or "certificatePassword" or "certificateThumbprint" or "certificateStoreName"
                    or "certificateStoreLocation" or "puid" or "homeAccountId" => IsTextOrNull(f.Value),
                "authMethod" => IsText(f.Value) && f.Value.GetString() is "interactiveBrowser" or "deviceCode"
                    or "clientSecret" or "certificateFile" or "certificateStore" or "managedIdentity" or "gitHubFederated"
                    or "azureDevOpsFederated" or "usernamePassword",
                "cloud" => IsText(f.Value) && f.Value.GetString() is "public" or "usGov" or "usGovHigh" or "usGovDod" or "china",
                "createdAt" => IsTime(f.Value),
                "lastUsedAt" or "tokenExpiresOn" => f.Value.ValueKind == JsonValueKind.Null || IsTime(f.Value),
                "environment" => f.Value.ValueKind == JsonValueKind.Null || IsV1Environment(f.Value),
                _ => false,
            });

    private static bool IsV1Environment(JsonElement environment)
        => environment.ValueKind == JsonValueKind.Object
            && environment.EnumerateObject().All(f => f.Name switch
            {
                "id" or "url" or "displayName" => IsText(f.Value),
                "uniqueName" or "organizationId" or "environmentId" or "type" or "region" => IsTextOrNull(f.Value),
                _ => false,
            });

    private static bool IsText(JsonElement element) => element.ValueKind == JsonValueKind.String;

    private static bool IsTextOrNull(JsonElement element) => element.ValueKind is JsonValueKind.String or JsonValueKind.Null;

    private static bool IsTime(JsonElement element) => IsText(element) && element.TryGetDateTimeOffset(out _);

    /// <summary>
    /// Checks whether a parsed file without faults that is not v1 is positively the current schema, as far as deserializing
    /// it does not already show. JSON that is something else would otherwise read as a collection with no profiles and be
    /// written over.
    /// </summary>
    private static bool IsCurrentSchema(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        var hasVersion = root.TryGetProperty("version", out var version);
        if (hasVersion && !(IsWholeNumber(version, out var declared) && declared >= CurrentVersion))
            return false;

        // The v1 marker in a file that does not declare a later version contradicts the rest of it.
        if (!hasVersion && root.TryGetProperty("activeIndex", out _))
            return false;

        if (!root.TryGetProperty("profiles", out var profiles))
        {
            // No profiles at all. Nothing else may be in there that a save would drop.
            return hasVersion && root.EnumerateObject().All(
                p => p.Name is "version" or "activeIndex" or ActiveIndexField or ActiveNameField);
        }

        return profiles.ValueKind == JsonValueKind.Array
            && profiles.EnumerateArray().All(HasIndex);
    }

    /// <summary>
    /// Whether an entry has the shape of a profile, an object with an index that is a whole number. <see cref="FindFault"/>
    /// has already refused one with two.
    /// </summary>
    private static bool HasIndex(JsonElement profile)
        => profile.ValueKind == JsonValueKind.Object
            && profile.TryGetProperty("index", out var index)
            && IsWholeNumber(index, out _);

    private static bool IsWholeNumber(JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    /// <summary>
    /// Handles migration from v1 by deleting the old file. The caller holds the cross-process lock, and the file was read
    /// under it, so the file deleted is the v1 file that was read.
    /// </summary>
    /// <remarks>
    /// Pre-release breaking change: v1 profiles are simply deleted.
    /// Users must re-authenticate with v2. When the path is a symbolic link, only the link is removed.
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
                ex) { Data = { [ErrorCodeData.Key] = "Validation.ProfilesFileInvalid" } };
        }
    }

    // ---- saving -------------------------------------------------------------------------------------------------------

    /// <summary>What a save writes, and the caller's profiles as they were when it was worked out.</summary>
    private readonly record struct SavePlan(string Text, string CallerText, bool IsCallerCollection, AuthProfile[] CallerProfiles);

    /// <summary>
    /// Works out the file's new content from the caller's collection and the file as it is now. The caller holds both locks.
    /// </summary>
    private SavePlan PlanSave(ProfileCollection collection, FileRead current)
    {
        ThrowIfUnreadable(current);

        if (current.IsV1)
        {
            _logger?.LogWarning("Replacing v1 profile schema at '{FilePath}' with schema v2.", _filePath);
        }

        RefuseNewerFile(current);

        // Ensure version is set correctly
        collection.Version = CurrentVersion;

        if (!_baselines.TryGetValue(collection, out var baselineText))
        {
            // Not a collection this store handed out: the caller means it as the whole content.
            RefuseRepeatedIndex(collection);
            var whole = Serialize(collection);
            return new SavePlan(whole, whole, true, collection.Profiles.ToArray());
        }

        RefuseAmbiguousFile(current);
        var theirs = ToObject(Serialize(current.Collection ?? new ProfileCollection()));
        var baseline = ToObject(baselineText);
        RenumberConflictingAdds(collection, baseline, theirs);
        RefuseRepeatedIndex(collection);
        CarryActiveRename(collection, baseline);

        var callerText = Serialize(collection);
        var mine = ToObject(callerText);
        var merged = MergeCollection(baseline, mine, theirs);
        var callerProfiles = collection.Profiles.ToArray();
        return JsonNode.DeepEquals(merged, mine)
            ? new SavePlan(callerText, callerText, true, callerProfiles)
            : new SavePlan(merged.ToJsonString(JsonOptions), callerText, false, callerProfiles);
    }

    /// <summary>
    /// Records a finished save: the caller's collection is now its own base, and the cache follows the file.
    /// <paramref name="eviction"/> is the save's own eviction. After a later one the collection is not cached, because
    /// the caller may have edited it again for a change that then failed.
    /// </summary>
    private void Saved(ProfileCollection collection, SavePlan plan, long eviction)
    {
        RecordBaseline(collection, plan.CallerProfiles, plan.CallerText);
        lock (_cacheGate)
        {
            // When the file also holds changes the caller's collection does not, the next load parses it.
            _cache = plan.IsCallerCollection && _evictions == eviction ? new CacheEntry(collection, plan.Text) : null;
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

    /// <summary>The lowest index that more than one profile has, or null when every index is used once.</summary>
    private static int? RepeatedIndex(ProfileCollection collection)
        => collection.Profiles
            .GroupBy(p => p.Index)
            .Where(g => g.Count() > 1)
            .Select(g => (int?)g.Key)
            .Min();

    /// <summary>
    /// Refuses a change onto a file that a newer PPDS wrote. This version can read it, but a save would drop every field
    /// it does not know and mark the file as its own version.
    /// </summary>
    private void RefuseNewerFile(FileRead current)
    {
        if (current.Collection is { Version: > CurrentVersion } newer)
            throw ProfilesFileException.Newer(_filePath, newer.Version);
    }

    /// <summary>
    /// Refuses a change onto a file in which two profiles have one index, because a profile is found again by its index.
    /// Running the command again does not help, so the failure is the one that says to correct the file by hand.
    /// </summary>
    private void RefuseAmbiguousFile(FileRead current)
    {
        if (current.Collection is { } collection && RepeatedIndex(collection) is { } index)
        {
            throw ProfilesFileException.From(_filePath, current.Text ?? string.Empty,
                new JsonException($"More than one profile has the index {index}."));
        }
    }

    /// <summary>Refuses to write a collection in which two profiles have one index.</summary>
    private void RefuseRepeatedIndex(ProfileCollection collection)
    {
        if (RepeatedIndex(collection) is { } index)
            throw Conflict($"two profiles would have the index {index}.");
    }

    /// <summary>
    /// When the caller renamed the profile that was active and left the active fields as they were read (reading
    /// <see cref="ProfileCollection.ActiveProfile"/> may have filled in the index), the active name follows the rename.
    /// Otherwise the old name would point at no profile and look like a selection the caller made.
    /// </summary>
    private static void CarryActiveRename(ProfileCollection collection, JsonObject baseline)
    {
        if (ResolveActive(baseline) is not { } active
            || ProfilesByIndex(baseline) is not { } baseProfiles
            || !baseProfiles.TryGetValue(active, out var before)
            || collection.GetByIndex(active) is not { } profile
            || string.Equals(before["name"]?.ToString(), profile.Name, StringComparison.Ordinal)
            || !JsonNode.DeepEquals(before["createdAt"], ToObject(Serialize(profile))["createdAt"]))
            return;

        var readIndex = baseline[ActiveIndexField]?.GetValue<int>();
        var readName = baseline[ActiveNameField]?.ToString();
        if ((collection.ActiveProfileIndex == active || collection.ActiveProfileIndex == readIndex)
            && string.Equals(collection.ActiveProfileName, readName, StringComparison.Ordinal))
            collection.ActiveProfileName = profile.Name;
    }

    /// <summary>
    /// Top-level fields one by one; the active profile's index and name together; the profiles list by index
    /// (<see cref="MergeProfiles"/>). The active name follows a rename the caller made. Then refuses a result whose active
    /// profile is not the one the caller selected, or that has two profiles with one name the file did not already have.
    /// </summary>
    private JsonObject MergeCollection(JsonObject baseline, JsonObject mine, JsonObject theirs)
    {
        // The active profile is one value held in two fields (a file may have only the name). The caller selected a
        // profile only when the profile its fields point at changed, so reading the name-only form (which fills in the
        // index in memory) is not taken for a selection. A new profile under the active one's old index is a selection.
        var baselineActive = ResolveActive(baseline);
        var callerSelected = ResolveActive(mine) != baselineActive || RecreatedAt(baselineActive, baseline, mine);

        // Deleting the active profile moves the active pointer to another profile (ProfileCollection.RemoveByIndex);
        // that is not a selection. If another process selected a different profile meanwhile, its choice is kept.
        if (callerSelected
            && baselineActive is { } deletedActive
            && ProfilesByIndex(mine) is { } mineByIndex
            && !mineByIndex.ContainsKey(deletedActive)
            && ResolveActive(theirs) is { } theirActive
            && theirActive != deletedActive)
        {
            callerSelected = false;
        }

        var activeSource = callerSelected ? mine : theirs;

        var result = new JsonObject();
        foreach (var key in Keys(mine, theirs, baseline))
        {
            var value = key switch
            {
                "profiles" => MergeProfiles(baseline[key], mine[key], theirs[key]),
                ActiveIndexField or ActiveNameField => activeSource[key],
                _ => Pick(baseline[key], mine[key], theirs[key]),
            };
            if (value != null)
                result[key] = value.DeepClone();
        }

        var resultProfiles = ProfilesByIndex(result);
        var myProfiles = ProfilesByIndex(mine);
        if (resultProfiles == null || myProfiles == null)
            return result;

        // The name may be all the file has to say which profile is active, so it follows when the caller renamed that
        // profile. A file that records only the name still does so afterwards.
        if (ResolveActive(activeSource) is { } active
            && ProfilesByIndex(baseline) is { } baseProfiles
            && baseProfiles.TryGetValue(active, out var before)
            && myProfiles.TryGetValue(active, out var after)
            && !JsonNode.DeepEquals(before["name"], after["name"]))
        {
            if (after["name"] is { } newName)
                result[ActiveNameField] = newName.DeepClone();
            else
                result.Remove(ActiveNameField);
        }

        if (callerSelected && ResolveActive(mine) is { } selected)
        {
            if (!resultProfiles.TryGetValue(selected, out var now) || !SameProfile(myProfiles[selected], now))
                throw Conflict($"the profile {Describe(myProfiles[selected])} was deleted, or replaced by another profile, so it cannot be made active.");
        }
        else if (!callerSelected && ResolveActive(theirs) is { } fileActive
            && (!resultProfiles.ContainsKey(fileActive) || RecreatedAt(fileActive, theirs, result)))
        {
            // The file's active profile (selected by another process meanwhile) is one the caller deleted: the result
            // would point at no profile, and the next profile created under that index would become active unselected.
            // The same holds when the caller has already put a new profile under that index.
            var theirProfiles = ProfilesByIndex(theirs)!;
            throw Conflict($"the profile {Describe(theirProfiles[fileActive])} was made active by another process, so it cannot be deleted from an older copy.");
        }

        var theirNames = new HashSet<string>(DuplicateNames(ProfilesByIndex(theirs)), StringComparer.OrdinalIgnoreCase);
        foreach (var name in DuplicateNames(resultProfiles))
        {
            if (!theirNames.Contains(name))
                throw Conflict($"two profiles would be named '{name}'.");
        }

        return result;
    }

    /// <summary>
    /// Profiles matched by index. One the caller did not change is taken as the file has it now (including deleted,
    /// added or replaced there); one changed on both sides is merged field by field. A profile the caller changed or
    /// deleted that the file no longer holds (deleted, or its index given to another profile) is a conflict. One the
    /// caller replaced by another profile is taken whole from the caller. One deleted on both sides stays deleted, unless
    /// the file now has it under another index, which is a conflict. Profiles that cannot be told apart by index are a
    /// conflict too, and the list is never taken whole from one side.
    /// </summary>
    private JsonNode? MergeProfiles(JsonNode? baseline, JsonNode? mine, JsonNode? theirs)
    {
        var baseProfiles = ProfilesByIndex(baseline);
        var myProfiles = ProfilesByIndex(mine);
        var theirProfiles = ProfilesByIndex(theirs);
        if (baseProfiles == null || myProfiles == null || theirProfiles == null)
            throw Conflict("two profiles had one index when they were read, so the change cannot be matched to a profile.");

        foreach (var (index, b) in baseProfiles)
        {
            if (!myProfiles.ContainsKey(index) && !theirProfiles.ContainsKey(index) && MovedElsewhere(b, baseProfiles, theirProfiles))
                throw Conflict($"the profile {Describe(b)} now has another index, so it cannot be deleted from an older copy.");
        }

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

    private JsonNode? MergeProfile(JsonObject? baseline, JsonObject? mine, JsonObject? theirs)
    {
        if (baseline == null)
            return mine ?? theirs; // added on one side (an add on both under one index was renumbered before)

        var callerChanged = mine == null || !JsonNode.DeepEquals(baseline, mine);
        if (theirs == null || !SameProfile(baseline, theirs))
        {
            // Deleted by another process, or its index now holds another profile.
            if (!callerChanged)
                return theirs;
            if (mine == null && theirs == null)
                return null; // deleted on both sides
            throw Conflict($"the profile {Describe(baseline)} was deleted, or replaced by another profile.");
        }

        // A delete or a rename was decided on the profile as the caller read it, so here the cached account fields and
        // fields filled in since then count as well.
        var callerRenamed = mine != null && !JsonNode.DeepEquals(baseline["name"], mine["name"]);
        if ((mine == null || callerRenamed) && !UnchangedSinceRead(baseline, theirs))
            throw Conflict($"the name or sign-in details of the profile {Describe(baseline)} changed, so it cannot be {(mine == null ? "deleted" : "renamed")} from an older copy.");

        if (mine == null)
            return null; // the caller deleted it

        var callerChangedIdentity = IdentityDiffers(baseline, mine);
        if (callerChangedIdentity && IdentityDiffers(baseline, theirs) && IdentityDiffers(mine, theirs))
            throw Conflict($"the sign-in identity of the profile {Describe(baseline)} was also changed by another process.");

        // The caller gave the index to another profile. What another process saved meanwhile, such as an environment,
        // was meant for the old one.
        if (!SameProfile(baseline, mine))
            return mine;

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

    /// <summary>
    /// Whether two forms of a profile at one index are the same profile: the same creation time, and no identity field
    /// (apart from the cached account fields) that both have set differs. A field one side has not filled in yet (a
    /// sign-in fills in the user name, for example) does not make them different.
    /// </summary>
    private static bool SameProfile(JsonObject first, JsonObject second)
    {
        if (!JsonNode.DeepEquals(first["createdAt"], second["createdAt"]))
            return false;

        foreach (var field in IdentityFields)
        {
            if (CachedAccountFields.Contains(field))
                continue;
            var a = first[field]?.ToString();
            var b = second[field]?.ToString();
            if (a != null && b != null && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether a profile still has the name (case included), the creation time and every sign-in field the caller read.
    /// Stricter than <see cref="SameProfile"/>, as the cached account fields count and a field set on one side only is a
    /// difference. Used only for a delete or a rename.
    /// </summary>
    private static bool UnchangedSinceRead(JsonObject read, JsonObject now)
        => JsonNode.DeepEquals(read["name"], now["name"])
            && JsonNode.DeepEquals(read["createdAt"], now["createdAt"])
            && !IdentityDiffers(read, now);

    /// <summary>
    /// Whether the file now has <paramref name="profile"/> unchanged under an index where the caller had read no such
    /// profile. Two alike profiles the caller had already read do not count.
    /// </summary>
    private static bool MovedElsewhere(
        JsonObject profile, Dictionary<int, JsonObject> baseProfiles, Dictionary<int, JsonObject> theirProfiles)
        => theirProfiles.Any(p => UnchangedSinceRead(profile, p.Value)
            && !(baseProfiles.TryGetValue(p.Key, out var read) && UnchangedSinceRead(profile, read)));

    /// <summary>
    /// Whether both collections have a profile at <paramref name="index"/> but not the same one by creation time. A
    /// changed sign-in identity alone does not count, as the profile was then edited and not created again.
    /// </summary>
    private static bool RecreatedAt(int? index, JsonObject before, JsonObject after)
        => index is { } i
            && ProfilesByIndex(before) is { } old && old.TryGetValue(i, out var first)
            && ProfilesByIndex(after) is { } now && now.TryGetValue(i, out var second)
            && !JsonNode.DeepEquals(first["createdAt"], second["createdAt"]);

    private static bool IdentityDiffers(JsonObject first, JsonObject second)
        => IdentityFields.Any(f => !JsonNode.DeepEquals(first[f], second[f]));

    /// <summary>
    /// The index of the profile a collection's active fields point at: the index when a profile has it, else the first
    /// profile with the name (as <see cref="ProfileCollection.ActiveProfile"/> resolves it); null when none.
    /// </summary>
    private static int? ResolveActive(JsonObject collection)
    {
        var profiles = ProfilesByIndex(collection);
        var index = collection[ActiveIndexField] is JsonValue indexValue && indexValue.TryGetValue<int>(out var i) ? i : (int?)null;
        if (profiles == null)
            return index;
        if (index is { } active && profiles.ContainsKey(active))
            return active;

        var name = collection[ActiveNameField] is JsonValue nameValue && nameValue.TryGetValue<string>(out var n) ? n : null;
        if (string.IsNullOrWhiteSpace(name))
            return null;
        foreach (var (profileIndex, profile) in profiles)
        {
            if (string.Equals(profile["name"]?.ToString(), name, StringComparison.OrdinalIgnoreCase))
                return profileIndex;
        }

        return null;
    }

    /// <summary>The names (ignoring case) that more than one profile has.</summary>
    private static IEnumerable<string> DuplicateNames(Dictionary<int, JsonObject>? profiles)
        => profiles == null
            ? Enumerable.Empty<string>()
            : profiles.Values
                .Select(p => p["name"]?.ToString())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .GroupBy(n => n!, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key);

    /// <summary>A profile as the messages name it: <c>[index] name</c>.</summary>
    private static string Describe(JsonObject profile)
    {
        var name = profile["name"]?.ToString();
        var index = profile["index"]?.ToString();
        return string.IsNullOrWhiteSpace(name) ? $"[{index}]" : $"[{index}] {name}";
    }

    private ProfileConflictException Conflict(string problem) => new(_filePath, problem);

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

    private static string DirectoryOf(string path) => Path.GetDirectoryName(Path.GetFullPath(path))!;

    /// <summary>
    /// The file a change works on: the profiles file, or the file it finally links to when it is a symbolic link, so the
    /// link is kept and the file it points at gets the new content. Each change resolves it once and uses the result for
    /// the lock, the read and the write. Deleting still works on <see cref="FilePath"/>, so it only removes the link. A
    /// link that cannot be followed throws, because another path would mean another lock or a replaced link.
    /// </summary>
    private string ResolveTarget()
    {
        if (!Directory.Exists(DirectoryOf(_filePath)))
            return _filePath;

        FileSystemInfo? target;
        try
        {
            target = File.ResolveLinkTarget(_filePath, returnFinalTarget: OperatingSystem.IsWindows());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return _filePath; // nothing there yet
        }

        if (target == null)
            return _filePath;
        if (!OperatingSystem.IsWindows())
            return FollowUnixLinks(Path.GetFullPath(_filePath));

        // Windows follows the link itself. The text it returned must already be a full path (a network path may not be),
        // as FullName would otherwise complete it from the current folder.
        return Path.IsPathFullyQualified(target.ToString())
            ? target.FullName
            : throw new IOException($"The symbolic link '{_filePath}' points at '{target}', which is not a full path.");
    }

    /// <summary>
    /// Follows every link in <paramref name="fullPath"/> the way the operating system does, folder by folder. .NET joins a
    /// relative link to the path as text, which gives another file when the link has <c>..</c> and its folder is a link too.
    /// </summary>
    private static string FollowUnixLinks(string fullPath)
    {
        var pending = new Stack<string>();
        PushParts(fullPath);

        var resolved = "/";
        var links = 0;
        while (pending.TryPop(out var part))
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? "/";
                continue;
            }

            var next = Path.Combine(resolved, part);
            var link = ReadUnixLink(next);
            if (link == null)
            {
                resolved = next;
                continue;
            }

            if (++links > MaxFollowedLinks)
                throw new IOException($"The symbolic link '{fullPath}' cannot be followed, as it leads through too many links.");
            if (link.StartsWith('/'))
                resolved = "/";
            PushParts(link);
        }

        return resolved;

        void PushParts(string path)
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = parts.Length - 1; i >= 0; i--)
                pending.Push(parts[i]);
        }
    }

    /// <summary>What the link at <paramref name="path"/> says, as written. Null when it is not a link or not there.</summary>
    private static string? ReadUnixLink(string path)
    {
        try
        {
            // ResolveLinkTarget throws when the path cannot be looked at, where LinkTarget would say it is not a link.
            if (File.ResolveLinkTarget(path, returnFinalTarget: false) == null)
                return null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        return new FileInfo(path).LinkTarget
            ?? throw new IOException($"The symbolic link '{path}' cannot be read.");
    }

    /// <summary>
    /// Takes the cross-process lock: opens the lock file beside <paramref name="target"/> (from <see cref="ResolveTarget"/>,
    /// so <see cref="LockFilePath"/> unless that is a link) exclusively, retrying with a short back-off until
    /// <see cref="LockTimeout"/>. Disposing the returned stream releases it. The caller holds <see cref="_lock"/>
    /// (always taken first, so the two locks are never taken in the other order). The lock is not fair: a waiter polls
    /// (5 ms doubling to 25 ms), so a process that saved without pause could keep another waiting; PPDS processes save
    /// once per user action.
    /// </summary>
    private async Task<FileStream> AcquireFileLockAsync(string target, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(5);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = TryOpenFileLock(target + ".lock", started, out var timedOut);
            if (stream != null)
                return stream;
            if (timedOut != null)
                throw timedOut;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 25));
        }
    }

    /// <summary>As <see cref="AcquireFileLockAsync"/>, for the synchronous members.</summary>
    private FileStream AcquireFileLock(string target)
    {
        var started = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(5);
        while (true)
        {
            var stream = TryOpenFileLock(target + ".lock", started, out var timedOut);
            if (stream != null)
                return stream;
            if (timedOut != null)
                throw timedOut;
            Thread.Sleep(delay);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 25));
        }
    }

    private FileStream? TryOpenFileLock(string lockPath, Stopwatch started, out ProfileStoreLockException? timedOut)
    {
        timedOut = null;
        Directory.CreateDirectory(DirectoryOf(lockPath));
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.None);
        }
        catch (IOException ex) when (ex is not (DirectoryNotFoundException or FileNotFoundException or PathTooLongException))
        {
            // Usually another process (or another store instance) holds the lock. Other I/O failures (a full disk, a
            // read-only file system) look the same here, so the message names the last failure as well.
            if (started.Elapsed >= LockTimeout)
            {
                timedOut = new ProfileStoreLockException(
                    $"PPDS could not take the profiles lock ({lockPath}) within " +
                    $"{LockTimeout.TotalSeconds:0.#} seconds, so the profiles were not read or changed. " +
                    "Usually another PPDS command is holding it: try again when it has finished. " +
                    $"The last failure was: {ex.Message}", FilePath, ex);
            }

            return null;
        }
    }

    private async Task WriteAsync(string text, string target, CancellationToken cancellationToken)
    {
        var temp = WriteTemporaryFile(text, target);
        try
        {
            var started = Stopwatch.StartNew();
            while (!TryReplace(temp, target, started))
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    private void Write(string text, string target)
    {
        var temp = WriteTemporaryFile(text, target);
        try
        {
            var started = Stopwatch.StartNew();
            while (!TryReplace(temp, target, started))
                Thread.Sleep(TimeSpan.FromMilliseconds(20));
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>
    /// Writes <paramref name="text"/> to a new temporary file beside <paramref name="target"/>, flushed to disk. On Linux
    /// and macOS it is created with the target's permissions (never wider), so the content is never readable by more
    /// users than the target allows. A temporary file the write fails part-way through is removed.
    /// </summary>
    private static string WriteTemporaryFile(string text, string target)
    {
        var directory = DirectoryOf(target);
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");

        UnixFileMode? targetMode = null;
        if (!OperatingSystem.IsWindows() && File.Exists(target))
        {
            try
            {
                targetMode = File.GetUnixFileMode(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file gets the default permissions for new files, as a first save does.
            }
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (targetMode is { } createMode && !OperatingSystem.IsWindows())
            options.UnixCreateMode = createMode; // narrowed further by the umask; set exactly below

        try
        {
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            if (targetMode is { } mode && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, mode);
        }
        catch
        {
            DeleteQuietly(temp);
            throw;
        }

        return temp;
    }

    /// <summary>
    /// Moves the temporary file over the profiles file: an atomic rename on Linux and macOS, MoveFileEx with replace on
    /// Windows. On Windows a program outside PPDS that has the file open without delete sharing (an editor, a virus
    /// scanner, an older PPDS version reading it) makes the move fail for a moment, so the caller retries within
    /// <see cref="LockTimeout"/>; after that the last failure is thrown and the file is unchanged.
    /// </summary>
    private bool TryReplace(string temp, string target, Stopwatch started)
    {
        try
        {
            File.Move(temp, target, overwrite: true);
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
