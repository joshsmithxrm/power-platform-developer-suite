using System.Text;
using Microsoft.Extensions.Logging;
using PPDS.Auth;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Models;

namespace PPDS.Cli.Services.WebResources;

/// <summary>
/// Orchestrates pull and push between Dataverse web resources and a local folder.
/// Composes <see cref="IWebResourceService"/> for Dataverse CRUD and manages the
/// local <see cref="WebResourceTrackingFile"/>.
/// </summary>
public class WebResourceSyncService : IWebResourceSyncService
{
    private const int DefaultDownloadParallelism = 8;
    private const int DefaultUploadParallelism = 4;

    /// <summary>Why a push to another environment does not find a resource that has the same name there (#2093).</summary>
    internal const string IdNotInOtherEnvironment =
        "the id recorded at the pull from the original environment was not found in the connected one. " +
        "A push to another environment works only for resources that have the same id in both, for example ones imported in a solution";

    // Path comparisons must be case-insensitive on Windows and macOS (default APFS/HFS+ are
    // case-insensitive), case-sensitive on Linux/other POSIX.
    private static readonly bool PathsAreCaseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private static readonly StringComparison PathComparison = PathsAreCaseInsensitive
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer = PathsAreCaseInsensitive
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly IWebResourceService _webResourceService;
    private readonly ILogger<WebResourceSyncService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebResourceSyncService"/> class.
    /// </summary>
    public WebResourceSyncService(
        IWebResourceService webResourceService,
        ILogger<WebResourceSyncService> logger)
    {
        _webResourceService = webResourceService ?? throw new ArgumentNullException(nameof(webResourceService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<PullResult> PullAsync(PullOptions options, IOperationProgress? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Resolve absolute folder path once for traversal checks
        var rootAbsolute = Path.GetFullPath(options.Folder);

        // Always read existing tracking — Force only governs the local-hash check below.
        // Skipping the read would erase out-of-scope entries on a partial pull.
        // Read before any server call: a folder tracked for another environment is refused untouched.
        RefuseLinkedTrackingFolder(rootAbsolute);
        var existingTracking = await ReadPullTrackingAsync(options.Folder, options.EnvironmentUrl, cancellationToken);

        progress?.ReportStatus("Listing web resources...");
        ListResult<WebResourceInfo> listResult;
        try
        {
            listResult = await _webResourceService.ListAsync(
                solutionId: options.SolutionId,
                textOnly: false,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (WebResourceReadFailure.Translate(ex, "the list of web resources", cancellationToken) is { } failure)
        {
            throw failure;
        }

        var totalServerCount = listResult.TotalCount;
        var resources = (IEnumerable<WebResourceInfo>)listResult.Items;

        if (options.TypeCodes is { Length: > 0 } typeCodes)
        {
            resources = resources.Where(r => typeCodes.Contains(r.WebResourceType));
        }

        if (!string.IsNullOrEmpty(options.NamePattern))
        {
            resources = resources.Where(r => r.Name.Contains(options.NamePattern, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = resources.ToList();

        Directory.CreateDirectory(rootAbsolute);

        // Preflight allows a new folder or an empty legacy tracker without an origin to bind to this
        // environment. Persist the binding before the first download can write an untracked file.
        if (string.IsNullOrEmpty(existingTracking?.EnvironmentUrl))
        {
            await WebResourceTrackingFile.WriteAsync(
                rootAbsolute,
                new WebResourceTrackingFile(
                    Version: WebResourceTrackingFile.CurrentVersion,
                    EnvironmentUrl: options.EnvironmentUrl,
                    Solution: options.SolutionUniqueName,
                    StripPrefix: options.StripPrefix,
                    PulledAt: DateTime.UtcNow,
                    Resources: new Dictionary<string, TrackedResource>(StringComparer.OrdinalIgnoreCase)),
                cancellationToken);
        }

        var pulled = new List<PulledResource>();
        var skipped = new List<SkippedResource>();
        var errors = new List<ErrorResource>();
        var newResourceEntries = new Dictionary<string, TrackedResource>(StringComparer.OrdinalIgnoreCase);

        // Per-resource path resolution + traversal validation up front so we can
        // skip downloads for invalid entries without occupying a download slot.
        var processable = new List<(WebResourceInfo Resource, string LocalPath, string AbsolutePath)>();
        var pathClaims = new Dictionary<string, string>(PathComparer);
        var realRoot = RealPath.Resolve(rootAbsolute);
        foreach (var resource in filtered)
        {
            if (IsUnsafeResourceName(resource.Name))
            {
                errors.Add(new ErrorResource(resource.Name, "name resolves outside target folder"));
                continue;
            }

            var localPath = ComputeLocalPath(resource.Name, options.StripPrefix, resource.FileExtension);
            var absolutePath = Path.GetFullPath(Path.Combine(rootAbsolute, localPath));
            if (!IsDescendantOf(absolutePath, rootAbsolute))
            {
                errors.Add(new ErrorResource(resource.Name, "name resolves outside target folder"));
                continue;
            }

            // A top-level name with a leading dot belongs to a tool (.git, .vscode, .ppds), not to a web resource.
            // A file that an earlier pull wrote there is still updated.
            if (resource.IsTextType && Path.GetRelativePath(rootAbsolute, absolutePath).StartsWith('.')
                && !IsTrackedAt(existingTracking, resource.Name, rootAbsolute, absolutePath))
            {
                errors.Add(new ErrorResource(resource.Name, options.StripPrefix
                    ? "local path would start with a dot, as the folders of Git and other tools do (omit --strip-prefix)"
                    : "local path would start with a dot, as the folders of Git and other tools do"));
                continue;
            }

            // Writing follows links, so the file must really be in the folder, and a link must not lead to the files of
            // a tool either. The folder itself may be a link.
            if (resource.IsTextType && LinkProblem(absolutePath, rootAbsolute, realRoot) is { } problem)
            {
                errors.Add(new ErrorResource(resource.Name, problem));
                continue;
            }

            // Strip-prefix can collapse different publisher prefixes to the same
            // local path (e.g. new_/scripts/app.js and dev_/scripts/app.js both
            // become scripts/app.js). Refuse to write the second-and-later
            // claimants rather than silently overwriting.
            if (pathClaims.TryGetValue(absolutePath, out var firstClaimant))
            {
                errors.Add(new ErrorResource(resource.Name, $"local path collides with '{firstClaimant}' (omit --strip-prefix or narrow with --solution)"));
                continue;
            }
            pathClaims[absolutePath] = resource.Name;

            processable.Add((resource, localPath, absolutePath));
        }

        // Local-modification check (skipped on hash mismatch unless --overwrite).
        var toDownload = new List<(WebResourceInfo Resource, string LocalPath, string AbsolutePath, bool IsNew, string? ConfirmContentHash)>();
        foreach (var (resource, localPath, absolutePath) in processable)
        {
            if (!resource.IsTextType)
            {
                // Binary types: record metadata in tracking file but do not download.
                skipped.Add(new SkippedResource(resource.Name, "binary type"));
                continue;
            }

            var existsLocally = File.Exists(absolutePath);
            string? confirmContentHash = null;
            if (!options.Force && existsLocally)
            {
                if (existingTracking != null && existingTracking.Resources.TryGetValue(resource.Name, out var prior))
                {
                    // With an unconfirmed push, the local file is compared with what that push sent.
                    var localHash = await WebResourceTrackingFile.ComputeHashAsync(absolutePath, cancellationToken);
                    if (!HashEqual(localHash, prior.Pending?.FileHash ?? prior.Hash))
                    {
                        skipped.Add(new SkippedResource(resource.Name, "locally modified"));
                        continue;
                    }

                    // The file is only replaced once the server draft is shown to hold what was sent.
                    confirmContentHash = prior.Pending?.ContentHash;
                }
                else
                {
                    // Untracked local file present (no prior tracking entry). Don't clobber.
                    skipped.Add(new SkippedResource(resource.Name, "untracked local file exists"));
                    continue;
                }
            }

            toDownload.Add((resource, localPath, absolutePath, !existsLocally, confirmContentHash));
        }

        // Parallel download with throttling and CancellationToken propagation (R2)
        var totalToDownload = toDownload.Count;
        progress?.ReportStatus($"Downloading {totalToDownload} resource(s)...");
        using var semaphore = new SemaphoreSlim(DefaultDownloadParallelism);
        var completed = 0;
        var pulledLock = new object();

        async Task DownloadOneAsync((WebResourceInfo Resource, string LocalPath, string AbsolutePath, bool IsNew, string? ConfirmContentHash) item)
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var (resource, localPath, absolutePath, isNew, confirmContentHash) = item;
                var content = await _webResourceService.GetContentAsync(resource.Id, published: false, cancellationToken);
                if (content is null)
                {
                    // Deleted between the list and the read: nothing to download.
                    lock (pulledLock)
                    {
                        skipped.Add(new SkippedResource(resource.Name, "no content"));
                    }
                    return;
                }

                if (content.Content is null)
                {
                    // An existing text resource returned without its content is a failed read, never a skip or an
                    // empty file: the local file and its tracking entry are left as they were (#2084).
                    throw new PpdsException(
                        ErrorCodes.External.ServiceUnavailable,
                        "Dataverse returned the unpublished content of the web resource without its content. Retry the pull.");
                }

                if (confirmContentHash is not null && !HashEqual(ContentHash(content.Content), confirmContentHash))
                {
                    // The local file holds a push the server does not confirm; it may be the only copy of that text.
                    // The file and its tracking entry (with the pending write) are kept.
                    lock (pulledLock)
                    {
                        skipped.Add(new SkippedResource(resource.Name, "locally modified"));
                    }
                    return;
                }

                // Looked at again, because a link can have been put there during the download.
                if (LinkProblem(absolutePath, rootAbsolute, realRoot) is { } problem)
                {
                    lock (pulledLock)
                    {
                        errors.Add(new ErrorResource(resource.Name, problem));
                    }
                    return;
                }

                var directory = Path.GetDirectoryName(absolutePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                await File.WriteAllTextAsync(absolutePath, content.Content, cancellationToken);
                var hash = await WebResourceTrackingFile.ComputeHashAsync(absolutePath, cancellationToken);

                lock (pulledLock)
                {
                    pulled.Add(new PulledResource(resource.Name, localPath, isNew));
                    var contentHash = ContentHash(content.Content);
                    var unpublished = existingTracking?.Resources.GetValueOrDefault(resource.Name)?.Pending is { Publish: true } earlier
                        && HashEqual(earlier.ContentHash, contentHash);
                    newResourceEntries[resource.Name] = new TrackedResource(
                        resource.Id,
                        content.ModifiedOn ?? resource.ModifiedOn,
                        hash,
                        localPath,
                        resource.WebResourceType)
                    {
                        // The baseline text: what the server draft held, as read.
                        ContentHash = contentHash,
                        Pending = unpublished ? new PendingWrite(hash, contentHash, Publish: true) : null,
                    };
                    var done = Interlocked.Increment(ref completed);
                    progress?.ReportProgress(done, totalToDownload, resource.Name);
                }
            }
            catch (Exception ex) when (!IsStop(ex, cancellationToken))
            {
                _logger.LogWarning(ex, "Failed to download web resource {Name}", item.Resource.Name);
                lock (pulledLock)
                {
                    errors.Add(new ErrorResource(item.Resource.Name, ex.Message));
                }
            }
            finally
            {
                semaphore.Release();
            }
        }

        await Task.WhenAll(toDownload.Select(DownloadOneAsync));

        cancellationToken.ThrowIfCancellationRequested();

        // Record binary resources in tracking even though we did not download content.
        // Hash for binary entries is empty — push will skip these regardless.
        foreach (var (resource, localPath, _) in processable)
        {
            if (resource.IsTextType) continue;
            if (newResourceEntries.ContainsKey(resource.Name)) continue;
            newResourceEntries[resource.Name] = new TrackedResource(
                resource.Id,
                resource.ModifiedOn,
                Hash: string.Empty,
                localPath,
                resource.WebResourceType);
        }

        // Merge semantics. Three cases for an entry already in tracking:
        //   1. Present on the server but filtered out by --name/--type (out of scope): the pull
        //      never queried it ⇒ preserve the prior entry untouched.
        //   2. Present on the server and in scope: freshly downloaded entries win; skipped or
        //      errored entries retain their prior tracking.
        //   3. Absent from the server entirely: prune (resource was deleted or moved), unless the entry
        //      records an unconfirmed push, which is kept so the next push reconciles it.
        if (existingTracking != null)
        {
            var serverNames = listResult.Items.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inScopeNames = filtered.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, prior) in existingTracking.Resources)
            {
                if (newResourceEntries.ContainsKey(name)) continue; // already replaced by fresh entry
                if (!serverNames.Contains(name) && prior.Pending is null) continue; // pruned (no longer on server)
                if (inScopeNames.Contains(name))
                {
                    // In-scope and not freshly downloaded ⇒ skipped or errored ⇒ retain prior.
                    newResourceEntries[name] = prior;
                }
                else
                {
                    // Out-of-scope (filtered out), or kept for its pending write ⇒ preserve prior entry.
                    newResourceEntries[name] = prior;
                }
            }
        }

        var trackingFile = new WebResourceTrackingFile(
            Version: WebResourceTrackingFile.CurrentVersion,
            EnvironmentUrl: options.EnvironmentUrl,
            Solution: options.SolutionUniqueName,
            StripPrefix: options.StripPrefix,
            PulledAt: DateTime.UtcNow,
            Resources: newResourceEntries);

        await WebResourceTrackingFile.WriteAsync(rootAbsolute, trackingFile, cancellationToken);

        return new PullResult(totalServerCount, pulled, skipped, errors);
    }

    /// <inheritdoc />
    public async Task<PushResult> PushAsync(PushOptions options, IOperationProgress? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var rootAbsolute = Path.GetFullPath(options.Folder);

        if (File.Exists(rootAbsolute))
        {
            throw new PpdsException(
                ErrorCodes.Validation.InvalidValue,
                $"Path '{options.Folder}' is a file, not a folder. Pass the folder that contains the pulled web resources (the folder with the .ppds/webresources.json tracking file).");
        }

        if (!Directory.Exists(rootAbsolute))
        {
            throw new PpdsException(
                ErrorCodes.Validation.FileNotFound,
                $"Folder '{options.Folder}' does not exist. Run 'ppds webresources pull {options.Folder}' first.");
        }

        RefuseLinkedTrackingFolder(rootAbsolute);
        var tracking = await WebResourceTrackingFile.ReadAsync(rootAbsolute, cancellationToken)
            ?? throw new PpdsException(
                ErrorCodes.Validation.FileNotFound,
                $"Tracking file '{WebResourceTrackingFile.TrackingFileRelativePath}' not found in '{options.Folder}'. Run 'ppds webresources pull {options.Folder}' first.");

        // Only AllowOtherEnvironment lifts this check; OverwriteConflicts never does (#1716).
        if (!options.AllowOtherEnvironment && !UrlsEqual(tracking.EnvironmentUrl, options.CurrentEnvironmentUrl))
        {
            // Message choice only; the refusal itself does not depend on these branches.
            // A folder of unknown origin cannot be pulled into again (pull refuses it), hence "a new folder".
            var situation = string.IsNullOrEmpty(tracking.EnvironmentUrl)
                ? $"connected to '{options.CurrentEnvironmentUrl}' but the tracking file does not record the environment the folder was pulled from. " +
                  "Pull into a new folder from the environment you mean to push to"
                : $"connected to '{options.CurrentEnvironmentUrl}' but the folder was pulled from '{tracking.EnvironmentUrl}'. " +
                  "Connect to the environment the folder was pulled from";
            // Only true when conflict detection will run, i.e. --overwrite-conflicts was not given.
            var conflictNote = options.OverwriteConflicts
                ? string.Empty
                : " The conflict check still runs against the connected environment and compares it with the times recorded at the pull, " +
                  "so it usually reports each changed resource as a conflict; the conflict message then says how to overwrite.";
            throw new PpdsException(
                ErrorCodes.Connection.InvalidEnvironmentUrl,
                $"Environment mismatch: {situation}, or use --allow-other-environment to push to the connected environment.{conflictNote}");
        }

        // Reached only with AllowOtherEnvironment when the environments differ. Such a push is
        // never recorded in the tracking file (#2020): its pending writes are neither reconciled
        // nor changed, and local files are compared with the recorded environment's baseline.
        var otherEnvironment = !UrlsEqual(tracking.EnvironmentUrl, options.CurrentEnvironmentUrl);
        var record = !otherEnvironment;

        var skipped = new List<SkippedResource>();
        var errors = new List<ErrorResource>();
        var conflicts = new List<ConflictResource>();
        var candidates = new List<UploadItem>();
        var toReconcile = new List<UploadItem>();
        // Files that an earlier push uploaded but did not publish (#2098). Only filled when this push publishes.
        var arrived = new List<UploadItem>();
        var damaged = new List<string>();

        // Pull never records such a path, so the tracking file was changed by something else.
        var outside = tracking.Resources
            .Where(r => !IsDescendantOf(Path.GetFullPath(Path.Combine(rootAbsolute, r.Value.LocalPath)), rootAbsolute))
            .Select(r => r.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (outside.Count > 0)
        {
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                $"Nothing was pushed, because the tracking file '{WebResourceTrackingFile.TrackingFileRelativePath}' names files outside the folder for {outside.Count} web resource(s): {string.Join(", ", outside)}. " +
                "Pull into a new folder and make your changes there.");
        }

        // The text of a linked file would be sent too, so the file must really be in the folder. The folder itself may be a link.
        var realRoot = RealPath.Resolve(rootAbsolute);
        var linkedOut = tracking.Resources
            .Where(r => IsTextType(r.Value.WebResourceType))
            .Where(r => realRoot is null
                || RealPath.Resolve(Path.Combine(rootAbsolute, r.Value.LocalPath)) is not { } real
                || !IsDescendantOf(real, realRoot))
            .Select(r => r.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (linkedOut.Count > 0)
        {
            throw new PpdsException(ErrorCodes.Validation.PathOutsideWorkspace,
                $"Nothing was pushed, because {linkedOut.Count} web resource(s) have a local file that is not really in the folder: {string.Join(", ", linkedOut)}. " +
                "The file, or a folder above it, is a link to a place outside, or a link that cannot be followed. " +
                "Replace the link with a copy of the files, or have your build write into the folder.");
        }

        // A path with a dot name (.git/config, .env) belongs to a tool. Pull records one only for a web resource of that name.
        var toolFiles = tracking.Resources
            .Where(r => IsTextType(r.Value.WebResourceType) && LeadsToAToolFile(r.Key, r.Value, rootAbsolute, realRoot!))
            .Select(r => r.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (toolFiles.Count > 0)
        {
            throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                $"Nothing was pushed, because {toolFiles.Count} web resource(s) have a local file with a name that starts with a dot, or in a folder with such a name, and the web resource is not named so: {string.Join(", ", toolFiles)}. " +
                "Such files belong to Git and other tools. If a link leads there, replace it with a real file or folder. Otherwise pull into a new folder and make your changes there.");
        }

        // The entries as they will be written back. Only used for a push to the recorded environment.
        var current = new Dictionary<string, TrackedResource>(tracking.Resources, StringComparer.OrdinalIgnoreCase);
        var trackingChanged = false;

        // Phase 1: read each local file once. The hash recorded, the text sent and the text compared with
        // the server all come from these bytes, so an edit made while the push runs is never recorded as sent.
        foreach (var (name, entry) in tracking.Resources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsTextType(entry.WebResourceType))
            {
                skipped.Add(new SkippedResource(name, "binary type (read-only)"));
                continue;
            }

            var absolutePath = Path.GetFullPath(Path.Combine(rootAbsolute, entry.LocalPath));
            if (!File.Exists(absolutePath))
            {
                _logger.LogWarning("Tracked file missing from disk: {Path}", absolutePath);
                skipped.Add(new SkippedResource(name, "file deleted"));
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(absolutePath, cancellationToken);
            var fileHash = WebResourceTrackingFile.ComputeHash(bytes);
            var unsettled = record && entry.Pending is not null;
            if (!unsettled && HashEqual(fileHash, entry.Hash))
            {
                skipped.Add(new SkippedResource(name, "unchanged"));
                continue;
            }

            string content;
            try
            {
                content = TextFile.Decode(bytes, name);
            }
            catch (PpdsException)
            {
                damaged.Add(name);
                continue;
            }

            var item = new UploadItem(name, entry, absolutePath, new LocalSnapshot(fileHash, content, ContentHash(content)));

            if (unsettled)
            {
                // An earlier push is not confirmed: settle it before the unchanged check, even with
                // --overwrite-conflicts, so nothing is sent on the strength of an unverified baseline.
                toReconcile.Add(item);
                continue;
            }

            candidates.Add(item);
        }

        if (damaged.Count > 0)
        {
            // Sent as they are, the damaged characters would be stored as replacement characters (#2527).
            throw new PpdsException(ErrorCodes.Validation.InvalidValue,
                $"Nothing was pushed, because {damaged.Count} changed file(s) are not valid UTF-8 text: {string.Join(", ", damaged.Order(StringComparer.OrdinalIgnoreCase))}. " +
                "Save them as UTF-8 and push again.");
        }

        // Phase 1b: reconcile unconfirmed pushes with the server draft (recorded environment only).
        // A dry run reconciles in memory only.
        if (toReconcile.Count > 0)
        {
            progress?.ReportStatus($"Checking {toReconcile.Count} unconfirmed earlier upload(s) against the server...");
            var drafts = await ReadDraftsAsync(toReconcile, cancellationToken);

            foreach (var item in toReconcile)
            {
                var entry = item.Tracked;
                var pending = entry.Pending!;
                var read = drafts[item.Name];

                if (read.Failure is { } failure)
                {
                    errors.Add(new ErrorResource(item.Name,
                        $"An earlier upload of this resource is not confirmed and its draft could not be read to check it: {failure.Message} " +
                        "Nothing was uploaded for it; run the push again."));
                    continue;
                }

                if (read.Content is null)
                {
                    // Absent: neither the earlier upload nor a new one can be confirmed. --overwrite-conflicts
                    // only overwrites a resource that exists.
                    conflicts.Add(new ConflictResource(item.Name, entry.ModifiedOn, null));
                    continue;
                }

                if (read.Content.Content is not { } draftText)
                {
                    errors.Add(new ErrorResource(item.Name,
                        "An earlier upload of this resource is not confirmed and Dataverse returned its draft without the content. " +
                        "Nothing was uploaded for it; run the push again."));
                    continue;
                }

                var draftHash = ContentHash(draftText);
                var draftHoldsLocal = HashEqual(draftHash, item.Local.ContentHash);
                var draftHoldsSent = HashEqual(draftHash, pending.ContentHash);

                if (draftHoldsLocal || draftHoldsSent)
                {
                    // The draft's text and its modified time come from the same read, so together they are a
                    // baseline: the content is known to be on the server as of that time.
                    if (read.Content.ModifiedOn is not { } draftModifiedOn)
                    {
                        errors.Add(new ErrorResource(item.Name,
                            "An earlier upload of this resource is not confirmed: its draft was returned without a modified time, " +
                            "so no baseline can be recorded. Nothing was uploaded for it; run the push again."));
                        continue;
                    }

                    var verified = entry with
                    {
                        // The local file is already on the server: adopt it. Otherwise the earlier upload landed.
                        Hash = draftHoldsLocal ? item.Local.FileHash : pending.FileHash,
                        ModifiedOn = draftModifiedOn,
                        ContentHash = draftHash,
                        Pending = null,
                    };
                    trackingChanged = true;
                    if (!HashEqual(item.Local.FileHash, verified.Hash))
                    {
                        current[item.Name] = verified;
                        candidates.Add(item with { Tracked = verified, PublishOwed = pending.Publish });
                    }
                    else if (options.Publish || pending.Publish)
                    {
                        var unpublished = item with { Tracked = verified, PublishOwed = true };
                        current[item.Name] = Unpublished(unpublished, verified);
                        if (options.Publish) arrived.Add(unpublished);
                        skipped.Add(new SkippedResource(item.Name, options.Publish ? "already uploaded by an earlier push" : "unchanged, publish still pending"));
                    }
                    else
                    {
                        current[item.Name] = verified;
                        skipped.Add(new SkippedResource(item.Name, "unchanged"));
                    }
                    continue;
                }

                if (entry.ContentHash is { } baselineContentHash
                    && HashEqual(draftHash, baselineContentHash)
                    && entry.ModifiedOn is not null && read.Content.ModifiedOn is not null
                    && ModifiedOnEqual(read.Content.ModifiedOn, entry.ModifiedOn))
                {
                    // The draft still holds the baseline's text with the baseline's modified time, so nothing has been
                    // written since the baseline: the earlier upload did not land. Back to the baseline; the normal
                    // checks follow. A matching time alone is not enough: another write can carry the same time,
                    // and without a recorded baseline text (older entries) the baseline cannot be proven.
                    var restored = entry with { Pending = null };
                    current[item.Name] = restored;
                    trackingChanged = true;

                    if (HashEqual(item.Local.FileHash, restored.Hash))
                    {
                        skipped.Add(new SkippedResource(item.Name, "unchanged"));
                    }
                    else
                    {
                        candidates.Add(item with { Tracked = restored, PublishOwed = pending.Publish });
                    }
                    continue;
                }

                if (options.OverwriteConflicts && read.Content.ModifiedOn is not null)
                {
                    // The draft exists, was read with its text and an actual modified time, and holds something
                    // else; overwriting it is what the option asks for. A draft without a modified time is not a
                    // known state to overwrite, so it stays a conflict (as an absent resource does).
                    candidates.Add(item with { PublishOwed = pending.Publish });
                    continue;
                }

                conflicts.Add(new ConflictResource(item.Name, entry.ModifiedOn, read.Content.ModifiedOn));
            }
        }

        // Phase 1c: a pull by a version before 2.0 saved a script that is not UTF-8 with replacement characters. The server
        // still holds the original characters, and nothing changed there, so no conflict would stop the push (#2534).
        var suspects = candidates.Where(u => u.Local.Content.Contains('\uFFFD')).ToList();
        if (suspects.Count > 0)
        {
            foreach (var (name, read) in await ReadDraftsAsync(suspects, cancellationToken))
            {
                if (read.Failure is not { } failure) continue;
                candidates.RemoveAll(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));
                errors.Add(new ErrorResource(name, failure is PpdsException { ErrorCode: ErrorCodes.WebResource.NotEditable }
                    ? "Not uploaded: the file contains the replacement character (U+FFFD) where an earlier pull lost special characters, and Dataverse still holds the original. " +
                      "Put the right characters back into the file and push again."
                    : $"Not uploaded: the file contains the replacement character (U+FFFD), and the draft could not be read to check whether an earlier pull lost characters. {failure.Message}"));
            }
        }

        // The names in the tracking file are only as good as the file. For a dot path, Dataverse must know the web resource
        // by that name, or a changed tracking file could still name .env as one.
        foreach (var item in candidates.Where(u => DotNames(u.Tracked.LocalPath).Any()))
        {
            WebResourceInfo? known;
            try
            {
                known = await _webResourceService.GetAsync(item.Tracked.Id, cancellationToken);
            }
            catch (Exception ex) when (WebResourceReadFailure.Translate(ex, "the name of the web resource", cancellationToken) is { } failure)
            {
                throw failure;
            }

            // One that no longer exists is reported below, and is never created.
            if (known is not null && !string.Equals(known.Name, item.Name, StringComparison.OrdinalIgnoreCase))
            {
                throw new PpdsException(ErrorCodes.Validation.SchemaInvalid,
                    $"Nothing was pushed, because the tracking file '{WebResourceTrackingFile.TrackingFileRelativePath}' names '{item.Name}' for the web resource '{known.Name}'. " +
                    "Pull into a new folder and make your changes there.");
            }
        }

        // Phase 2: server modifiedOn check (parallel, R2). Per-item failures are recorded so a
        // single transient error does not abort the whole push (D4 — wrap, don't propagate raw).
        if (candidates.Count > 0)
        {
            progress?.ReportStatus(options.OverwriteConflicts
                ? $"Skipping the server conflict check for {candidates.Count} resource(s) (--overwrite-conflicts)."
                : $"Checking {candidates.Count} resource(s) for server conflicts...");
        }
        var versions = new Dictionary<string, WebResourceVersion?>(StringComparer.OrdinalIgnoreCase);
        if (!options.OverwriteConflicts && candidates.Count > 0)
        {
            using var conflictSemaphore = new SemaphoreSlim(DefaultUploadParallelism);
            var fetchErrored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fetchLock = new object();

            async Task FetchOneAsync(UploadItem item)
            {
                await conflictSemaphore.WaitAsync(cancellationToken);
                try
                {
                    var serverModified = await _webResourceService.GetModifiedOnAsync(item.Tracked.Id, cancellationToken);
                    if (serverModified is not null && string.IsNullOrWhiteSpace(serverModified.RowVersion))
                        throw new InvalidOperationException("The web resource has no row version. Nothing was written.");
                    lock (fetchLock)
                    {
                        versions[item.Name] = serverModified;
                    }
                }
                catch (Exception ex) when (!IsStop(ex, cancellationToken))
                {
                    _logger.LogWarning(ex, "Failed to query modifiedOn for web resource {Name}", item.Name);
                    lock (fetchLock)
                    {
                        errors.Add(new ErrorResource(item.Name, ex.Message));
                        fetchErrored.Add(item.Name);
                    }
                }
                finally
                {
                    conflictSemaphore.Release();
                }
            }

            await Task.WhenAll(candidates.Select(FetchOneAsync));

            // Drop items whose conflict-check errored: don't upload without a baseline.
            candidates = candidates.Where(u => !fetchErrored.Contains(u.Name)).ToList();

            foreach (var item in candidates)
            {
                var serverModified = versions[item.Name]?.ModifiedOn;
                if (serverModified is null || !ModifiedOnEqual(serverModified, item.Tracked.ModifiedOn))
                {
                    conflicts.Add(new ConflictResource(item.Name, item.Tracked.ModifiedOn, serverModified));
                }
            }
        }

        if (conflicts.Count > 0)
        {
            // All-or-nothing: do not push when conflicts exist. What reconciliation established is still kept.
            if (record && !options.DryRun && trackingChanged)
            {
                await WriteTrackingAsync(rootAbsolute, tracking, current, cancellationToken);
            }

            return new PushResult(
                Pushed: [],
                Conflicts: conflicts,
                Skipped: skipped,
                Errors: errors,
                DryRun: options.DryRun,
                PublishedCount: 0,
                OtherEnvironment: otherEnvironment);
        }

        if (options.DryRun)
        {
            // The caller writes the summary from the result, here and after a real push (#2057).
            var pushedDryRun = candidates.Select(u => new PushedResource(u.Name, u.Tracked.LocalPath)).ToList();
            return new PushResult(
                Pushed: pushedDryRun,
                Conflicts: [],
                Skipped: skipped,
                Errors: errors,
                DryRun: true,
                PublishedCount: 0,
                OtherEnvironment: otherEnvironment);
        }

        // Record every upload as pending before anything is sent. If the push stops after a write has reached
        // the server (an error, a cancellation, a crash, or a read-back that fails), the next push finds the
        // pending write and checks it against the server draft before sending anything for that resource.
        // Hash and ModifiedOn stay at the last verified baseline until the read-back confirms the upload.
        if (record && candidates.Count > 0)
        {
            foreach (var item in candidates)
            {
                current[item.Name] = item.Tracked with { Pending = new PendingWrite(item.Local.FileHash, item.Local.ContentHash, options.Publish || item.PublishOwed) };
            }
            await WriteTrackingAsync(rootAbsolute, tracking, current, cancellationToken);
            trackingChanged = false;
        }
        else if (record && trackingChanged)
        {
            await WriteTrackingAsync(rootAbsolute, tracking, current, cancellationToken);
            trackingChanged = false;
        }

        // Phase 3: parallel uploads (R2). Per-item exceptions are recorded so partial successes
        // still flow into the read-back below.
        if (candidates.Count > 0) progress?.ReportStatus($"Uploading {candidates.Count} resource(s)...");
        var pushed = new List<PushedResource>();
        var uploaded = new List<UploadItem>();
        var uploadCompleted = 0;
        var uploadLock = new object();
        var publishedCount = 0;

        try
        {
            using (var uploadSemaphore = new SemaphoreSlim(DefaultUploadParallelism))
            {
                // Counts a file that was refused or failed too. Called with uploadLock held.
                void ReportHandled(UploadItem item) => progress?.ReportProgress(++uploadCompleted, candidates.Count, item.Name);

                async Task UploadOneAsync(UploadItem item)
                {
                    await uploadSemaphore.WaitAsync(cancellationToken);
                    try
                    {
                        await _webResourceService.UpdateContentAsync(item.Tracked.Id, item.Local.Content, cancellationToken, options.OverwriteConflicts ? null : versions[item.Name]!.RowVersion);
                        lock (uploadLock)
                        {
                            pushed.Add(new PushedResource(item.Name, item.Tracked.LocalPath));
                            uploaded.Add(item);
                            ReportHandled(item);
                        }
                    }
                    catch (PpdsException ex) when (ex.ErrorCode == ErrorCodes.WebResource.Conflict)
                    {
                        lock (uploadLock)
                        {
                            conflicts.Add(new ConflictResource(item.Name, item.Tracked.ModifiedOn, null, ChangedDuringUpload: true));
                            if (record)
                            {
                                current[item.Name] = item.Tracked;
                                trackingChanged = true;
                            }
                            ReportHandled(item);
                        }
                    }
                    catch (Exception ex) when (otherEnvironment && IsNotFound(ex))
                    {
                        _logger.LogWarning(ex, "Web resource {Name} has no record with the tracked id in the connected environment", item.Name);
                        lock (uploadLock)
                        {
                            errors.Add(new ErrorResource(item.Name, $"Not uploaded: {IdNotInOtherEnvironment}."));
                            ReportHandled(item);
                        }
                    }
                    catch (Exception ex) when (!IsStop(ex, cancellationToken))
                    {
                        // Whether the write reached the server is unknown; its pending entry stays for the next push.
                        _logger.LogWarning(ex, "Failed to upload web resource {Name}", item.Name);
                        lock (uploadLock)
                        {
                            errors.Add(WriteFailure(item.Name, ex));
                            ReportHandled(item);
                        }
                    }
                    finally
                    {
                        uploadSemaphore.Release();
                    }
                }

                await Task.WhenAll(candidates.Select(UploadOneAsync));
            }

            var toPublish = uploaded.Concat(arrived).ToList();
            var published = false;
            if (options.Publish && toPublish.Count > 0)
            {
                progress?.ReportStatus($"Publishing {toPublish.Count} resource(s)...");
                try
                {
                    publishedCount = await _webResourceService.PublishAsync(toPublish.Select(u => u.Tracked.Id).ToList(), cancellationToken);
                    published = true;
                }
                catch (Exception ex) when (!IsStop(ex, cancellationToken))
                {
                    // Record but do not throw — successful uploads still need their read-back.
                    _logger.LogWarning(ex, "Publish failed for {Count} uploaded web resource(s)", toPublish.Count);
                    var failure = WriteFailure("(publish)", ex);
                    errors.Add(failure with
                    {
                        Error = $"{failure.Error} Uploaded, but maybe not published: {string.Join(", ", toPublish.Select(u => u.Name))}. The next push with --publish publishes them.",
                    });
                }
            }

            // Publishing changes the modified time, so what an earlier push uploaded is read back as well.
            var toConfirm = published ? toPublish : uploaded;

            // Phase 4: confirm each upload by reading the draft back. Only a draft that holds the text sent, with a
            // modified time from the same read, becomes the new baseline; anything else stays pending.
            //
            // Only a push to the environment the tracking file records is recorded (#2020). The file
            // holds one baseline, for that environment: writing another environment's modifiedOn and
            // the new hashes into it would make the next push to the recorded environment skip files
            // it never received and report conflicts that do not exist, and the next pull treat edits
            // as already pulled. After a push to another environment the file is left exactly as it
            // was, so every later push or pull compares with what the recorded environment had.
            if (uploaded.Count > 0 && otherEnvironment)
            {
                _logger.LogDebug(
                    "Pushed {Count} web resource(s) to an environment other than the one the tracking file records; the tracking file is not updated",
                    uploaded.Count);
            }
            else if (toConfirm.Count > 0)
            {
                progress?.ReportStatus($"Confirming {toConfirm.Count} upload(s)...");
                var drafts = await ReadDraftsAsync(toConfirm, cancellationToken);
                foreach (var item in toConfirm)
                {
                    var read = drafts[item.Name];
                    if (read.Failure is null
                        && read.Content is { Content: { } draftText, ModifiedOn: { } draftModifiedOn }
                        && HashEqual(ContentHash(draftText), item.Local.ContentHash))
                    {
                        var confirmed = item.Tracked with
                        {
                            Hash = item.Local.FileHash,
                            ModifiedOn = draftModifiedOn,
                            ContentHash = item.Local.ContentHash,
                            Pending = null,
                        };
                        current[item.Name] = !published && (options.Publish || item.PublishOwed) ? Unpublished(item, confirmed) : confirmed;
                        trackingChanged = true;
                    }
                    else
                    {
                        errors.Add(new ErrorResource(item.Name, UnconfirmedUploadMessage(read)));
                    }
                }
            }
        }
        catch (Exception ex) when (record && trackingChanged)
        {
            // A cancellation or failure after some uploads were confirmed: keep what was confirmed. The pending
            // entries written before the uploads are already on disk, so nothing else is lost if this fails too.
            try
            {
                await WriteTrackingAsync(rootAbsolute, tracking, current, CancellationToken.None);
            }
            catch (Exception writeEx)
            {
                _logger.LogWarning(writeEx, "Could not record confirmed uploads after the push stopped: {Message}", ex.Message);
            }
            throw;
        }

        if (record && trackingChanged)
        {
            try
            {
                await WriteTrackingAsync(rootAbsolute, tracking, current, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Tracking write failed after uploads — surface as a structured error. The uploads stay recorded
                // as pending (written before they were sent), so the next push reconciles them.
                throw new PpdsException(
                    ErrorCodes.Operation.PartialFailure,
                    $"Uploaded {pushed.Count} resource(s) but failed to update the local tracking file. The uploads remain recorded as pending; the next push checks them against the server before sending anything for them.",
                    ex);
            }
        }

        return new PushResult(
            Pushed: pushed,
            Conflicts: conflicts,
            Skipped: skipped,
            Errors: errors,
            DryRun: false,
            PublishedCount: publishedCount,
            OtherEnvironment: otherEnvironment);
    }

    /// <summary>
    /// Refuses a pull that would mix environments in one tracking file: a folder tracked for another environment,
    /// or tracked entries whose environment is not recorded. Every such pull is refused, including a filtered or
    /// forced one, before any server call or write. A folder without a tracking file (or with an empty one that
    /// records no environment) is not refused: as before, existing files are skipped unless --overwrite is given.
    /// </summary>
    internal static async Task<WebResourceTrackingFile?> ReadPullTrackingAsync(
        string folder, string environmentUrl, CancellationToken cancellationToken)
    {
        var tracking = await WebResourceTrackingFile.ReadAsync(Path.GetFullPath(folder), cancellationToken);
        if (tracking is null)
            return null;

        if (string.IsNullOrEmpty(tracking.EnvironmentUrl))
        {
            if (tracking.Resources.Count == 0)
            {
                return tracking;
            }

            throw new PpdsException(
                ErrorCodes.Connection.InvalidEnvironmentUrl,
                $"Pull refused: the tracking file in '{folder}' records {tracking.Resources.Count} resource(s) but not the environment they were pulled from, " +
                $"so their baselines cannot be told apart from those of '{environmentUrl}'. Pull into a new folder. Nothing was downloaded or changed.");
        }

        if (!UrlsEqual(tracking.EnvironmentUrl, environmentUrl))
        {
            throw new PpdsException(
                ErrorCodes.Connection.InvalidEnvironmentUrl,
                $"Pull refused: connected to '{environmentUrl}' but the folder '{folder}' was pulled from '{tracking.EnvironmentUrl}'. " +
                $"A pull from another environment, filtered or forced or not, would record that environment's files and times as those of '{tracking.EnvironmentUrl}'. " +
                $"Connect to '{tracking.EnvironmentUrl}', or pull into a new folder. Nothing was downloaded or changed.");
        }
        return tracking;
    }

    /// <summary>Reads the draft of each item in parallel; a failed read is returned, not thrown (stopping the command is).</summary>
    private async Task<Dictionary<string, DraftRead>> ReadDraftsAsync(IReadOnlyList<UploadItem> items, CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, DraftRead>(StringComparer.OrdinalIgnoreCase);
        var gate = new object();
        using var semaphore = new SemaphoreSlim(DefaultUploadParallelism);

        async Task ReadOneAsync(UploadItem item)
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var content = await _webResourceService.GetContentAsync(item.Tracked.Id, published: false, cancellationToken);
                lock (gate)
                {
                    results[item.Name] = new DraftRead(content, null);
                }
            }
            catch (Exception ex) when (!IsStop(ex, cancellationToken))
            {
                _logger.LogWarning(ex, "Failed to read the draft of web resource {Name}", item.Name);
                lock (gate)
                {
                    results[item.Name] = new DraftRead(null, ex);
                }
            }
            finally
            {
                semaphore.Release();
            }
        }

        await Task.WhenAll(items.Select(ReadOneAsync));
        return results;
    }

    /// <summary>The entry of a text that is on the server and still has to be published, which the next push with Publish does.</summary>
    private static TrackedResource Unpublished(UploadItem item, TrackedResource verified)
        => verified with { Pending = new PendingWrite(item.Local.FileHash, item.Local.ContentHash, Publish: true) };

    private static string UnconfirmedUploadMessage(DraftRead read)
    {
        var reason = read switch
        {
            { Failure: { } failure } => $"reading the draft back failed: {failure.Message}",
            { Content: null } => "the resource was not found when its draft was read back",
            { Content.Content: null } => "Dataverse returned the draft without its content",
            { Content.ModifiedOn: null } => "the draft was returned without a modified time",
            _ => "the draft read back does not hold the text that was sent (it may have been changed since)",
        };
        return $"Uploaded, but not confirmed: {reason}. The upload is recorded as pending; the next push checks it against the server before sending anything for this resource.";
    }

    private static Task WriteTrackingAsync(
        string rootAbsolute,
        WebResourceTrackingFile tracking,
        Dictionary<string, TrackedResource> resources,
        CancellationToken cancellationToken)
        => WebResourceTrackingFile.WriteAsync(
            rootAbsolute,
            tracking with { Resources = new Dictionary<string, TrackedResource>(resources, StringComparer.OrdinalIgnoreCase) },
            cancellationToken);

    private static bool IsNotFound(Exception ex)
        => ex is PpdsException { ErrorCode: ErrorCodes.WebResource.NotFound } || MissingRecord.IsReportedBy(ex);

    /// <summary>Why a write failed. When Dataverse did not answer, it says that the change may have been made.</summary>
    private static ErrorResource WriteFailure(string name, Exception ex)
        => ExceptionMapper.Map(ex) is { Code: ErrorCodes.Operation.WriteNotConfirmed } unconfirmed
            ? new ErrorResource(name, unconfirmed.Message, NotAnswered: true)
            : new ErrorResource(name, ex is OperationCanceledException ? "Dataverse did not answer in time." : ex.Message);

    /// <summary>
    /// Whether the caller stopped the work. A request that got no answer in time can end in the same exception; that is
    /// a failure of one web resource, and the others go on (#2098).
    /// </summary>
    private static bool IsStop(Exception ex, CancellationToken cancellationToken)
        => ex is OperationCanceledException && cancellationToken.IsCancellationRequested;

    /// <summary>SHA256 of the UTF-8 encoding of a text, as sent by <see cref="IWebResourceService.UpdateContentAsync(Guid, string, CancellationToken, string?)"/>.</summary>
    private static string ContentHash(string text) => WebResourceTrackingFile.ComputeHash(Encoding.UTF8.GetBytes(text));

    private static bool HashEqual(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsTextType(int code) => code is 1 or 2 or 3 or 4 or 9 or 11 or 12;

    private static bool ModifiedOnEqual(DateTime? a, DateTime? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        // Allow sub-second drift introduced by serialization round-trips.
        return Math.Abs((a.Value - b.Value).TotalMilliseconds) < 1;
    }

    private static bool UrlsEqual(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return true;
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return string.Equals(EnvironmentAddress.Secure(a).TrimEnd('/'), EnvironmentAddress.Secure(b).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether an earlier pull wrote the web resource to this path. PPDS's own folder never counts: a pull doesn't write there.
    /// </summary>
    private static bool IsTrackedAt(WebResourceTrackingFile? tracking, string name, string rootAbsolute, string absolutePath)
        => tracking is not null
            && tracking.Resources.TryGetValue(name, out var tracked)
            && !IsDescendantOf(absolutePath, Path.Combine(rootAbsolute, ".ppds"))
            && string.Equals(Path.GetFullPath(Path.Combine(rootAbsolute, tracked.LocalPath)), absolutePath, PathComparison);

    /// <summary>PPDS writes its tracking file into <c>.ppds</c>, so that folder must not be a link to a place outside.</summary>
    private static void RefuseLinkedTrackingFolder(string rootAbsolute)
    {
        var folder = Path.GetDirectoryName(Path.Combine(rootAbsolute, WebResourceTrackingFile.TrackingFileRelativePath))!;
        if (RealPath.Resolve(rootAbsolute) is { } realRoot
            && RealPath.Resolve(folder) is { } real
            && IsDescendantOf(real, realRoot))
        {
            return;
        }

        throw new PpdsException(ErrorCodes.Validation.PathOutsideWorkspace,
            $"The folder '{folder}' is a link to a place outside, or a link that cannot be followed. Nothing was read or changed. Remove the link, or use a new folder.");
    }

    /// <summary>
    /// Whether the file, as recorded or where its links lead, has a dot name on its path that the web resource's own name
    /// does not have.
    /// </summary>
    private static bool LeadsToAToolFile(string name, TrackedResource entry, string rootAbsolute, string realRoot)
    {
        var recorded = Path.GetRelativePath(rootAbsolute, Path.GetFullPath(Path.Combine(rootAbsolute, entry.LocalPath)));
        var real = Path.GetRelativePath(realRoot, RealPath.Resolve(Path.Combine(rootAbsolute, entry.LocalPath))!);
        return (DotNames(recorded).Any() && !IsPathOf(name, recorded)) || DotNames(real).Except(DotNames(recorded)).Any();

        // An extension is only added to a name without one, so it is taken from the path.
        static bool IsPathOf(string name, string path)
            => new[] { false, true }.Any(strip => string.Equals(
                Path.GetFullPath(Path.Combine(Path.GetTempPath(), ComputeLocalPath(name, strip, Path.GetExtension(path).TrimStart('.')))),
                Path.GetFullPath(Path.Combine(Path.GetTempPath(), path)),
                PathComparison));
    }

    /// <summary>Why a pull must not write to the path, because of a link on it; null when it may.</summary>
    private static string? LinkProblem(string absolutePath, string rootAbsolute, string? realRoot)
    {
        var realPath = RealPath.Resolve(absolutePath);
        if (realRoot is null || realPath is null || !IsDescendantOf(realPath, realRoot))
            return "a link leads out of the folder or cannot be followed (replace the link with a real file or folder)";

        return DotNames(Path.GetRelativePath(realRoot, realPath)).Except(DotNames(Path.GetRelativePath(rootAbsolute, absolutePath))).Any()
            ? "a link leads to a path with a name that starts with a dot, as the folders of Git and other tools do"
            : null;
    }

    private static IEnumerable<string> DotNames(string path)
        => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Where(part => IsDotName(part, OperatingSystem.IsWindows()));

    /// <summary>
    /// Whether a file or folder name starts with a dot. On Windows also a short name such as <c>GIT~1</c>, which can stand
    /// for one.
    /// </summary>
    internal static bool IsDotName(string name, bool windows)
        => name.StartsWith('.') || (windows && name.IndexOf('~') is var tilde and >= 0 && tilde + 1 < name.Length && char.IsAsciiDigit(name[tilde + 1]));

    private static bool IsDescendantOf(string candidate, string root)
    {
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedCandidate = candidate;
        if (string.Equals(normalizedCandidate, normalizedRoot, PathComparison))
        {
            return true;
        }
        var prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Rejects names that could resolve to a path outside the workspace even before
    /// <see cref="ComputeLocalPath"/> normalizes them — drive letters, UNC prefixes, rooted paths.
    /// </summary>
    private static bool IsUnsafeResourceName(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        if (name.Contains(':')) return true;            // C:\evil, file://...
        if (name.Contains(@"\\")) return true;          // UNC \\server\share
        if (Path.IsPathRooted(name)) return true;       // /etc/passwd on POSIX, etc.
        return false;
    }

    private static string ComputeLocalPath(string resourceName, bool stripPrefix, string fileExtension)
    {
        var sanitized = SanitizeName(resourceName);

        if (stripPrefix)
        {
            // Pattern: <prefix>_<rest> at the start, e.g. new_/scripts/app.js → scripts/app.js
            // Detect by looking for the first '_' before the first '/'.
            var firstSlash = sanitized.IndexOf('/');
            if (firstSlash > 0)
            {
                var prefixSegment = sanitized[..firstSlash];
                var underscore = prefixSegment.IndexOf('_');
                if (underscore >= 0)
                {
                    sanitized = sanitized[(underscore + 1)..];
                    if (sanitized.StartsWith('/'))
                    {
                        sanitized = sanitized[1..];
                    }
                }
            }
        }

        if (!Path.HasExtension(sanitized))
        {
            sanitized += "." + fileExtension;
        }

        return sanitized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static string SanitizeName(string name)
    {
        // Defense in depth: collapse leading separators. Names with rooted/UNC/drive-letter
        // forms are rejected upstream by IsUnsafeResourceName.
        return name.TrimStart('/', '\\');
    }

    /// <summary>
    /// A local file read once: the hash of its bytes and the text decoded from those same bytes, without a byte order
    /// mark. The text can therefore differ from the bytes, hence two hashes.
    /// </summary>
    private sealed record LocalSnapshot(string FileHash, string Content, string ContentHash);

    private sealed record UploadItem(string Name, TrackedResource Tracked, string AbsolutePath, LocalSnapshot Local)
    {
        /// <summary>An earlier push was to publish this file and did not; it stays pending until a push publishes it.</summary>
        public bool PublishOwed { get; init; }
    }

    /// <summary>
    /// One draft read: <see cref="Failure"/> set when the read failed; otherwise <see cref="Content"/> is null only when
    /// the resource is absent, and its <see cref="WebResourceContent.Content"/> is null when the text was unavailable
    /// ("" is valid empty text).
    /// </summary>
    private sealed record DraftRead(WebResourceContent? Content, Exception? Failure);
}
