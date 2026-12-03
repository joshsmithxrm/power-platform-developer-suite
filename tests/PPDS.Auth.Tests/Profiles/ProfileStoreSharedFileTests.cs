using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using PPDS.Auth.Profiles;
using Xunit;

namespace PPDS.Auth.Tests.Profiles;

/// <summary>
/// Two store instances on one file stand for two processes (the daemon or the TUI, and the CLI): each has its own
/// in-process lock and cache, so only the cross-process lock on <c>profiles.json.lock</c>, the fresh read on every load
/// and the merge on every save keep them from undoing each other (#1828). A file that cannot be read is never deleted,
/// and a reader never sees part of a write (#2001). Every test works in its own temporary folder.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProfileStoreSharedFileTests : IDisposable
{
    private const string DevUrl = "https://dev.crm.dynamics.com";
    private const string ProdUrl = "https://prod.crm.dynamics.com";

    private readonly string _dir;
    private readonly string _path;

    public ProfileStoreSharedFileTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ppds-profiles-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "profiles.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>The file as a fresh store reads it.</summary>
    private ProfileCollection FileState()
    {
        using var fresh = new ProfileStore(_path);
        return fresh.Load();
    }

    /// <summary>Two profiles, the first active with the dev environment.</summary>
    private async Task SeedAsync()
    {
        using var seed = new ProfileStore(_path);
        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "one", Username = "one@contoso.com", Environment = EnvironmentInfo.Create(DevUrl, "Dev") });
        collection.Add(new AuthProfile { Name = "two", Username = "two@contoso.com" });
        await seed.SaveAsync(collection);
    }

    // ---- #1828: one process no longer undoes another's change ---------------------------------------------------------

    /// <summary>
    /// The issue's case: the daemon (A) loaded the profiles at start-up; the CLI (B) runs <c>env select</c>; then the
    /// daemon records last-used time on its first connection. The CLI's selection survives.
    /// </summary>
    [Fact]
    public async Task ASecondStoresEnvSelect_SurvivesTheFirstStoresUnrelatedProfileUpdate()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        _ = await daemon.LoadAsync();

        var cliCollection = await cli.LoadAsync();
        cliCollection.GetByName("one")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
        await cli.SaveAsync(cliCollection);

        var usedAt = DateTimeOffset.UtcNow;
        (await daemon.UpdateProfileAsync("one", p => p.LastUsedAt = usedAt)).Should().BeTrue();

        var one = FileState().GetByName("one")!;
        one.Environment!.Url.Should().Be(ProdUrl, "the CLI's env select must survive the daemon's update");
        one.LastUsedAt.Should().Be(usedAt);
    }

    /// <summary>
    /// The same with a whole-collection save from a copy loaded before the other change: the daemon (A) runs
    /// <c>auth/select</c> on the collection it loaded earlier, after the CLI (B) changed the environment.
    /// </summary>
    [Fact]
    public async Task ASaveFromAStaleCollection_KeepsTheOtherStoresChange_AndAppliesItsOwn()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        var stale = await daemon.LoadAsync();

        var cliCollection = await cli.LoadAsync();
        cliCollection.GetByName("one")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
        await cli.SaveAsync(cliCollection);

        stale.SetActiveByName("two");
        await daemon.SaveAsync(stale);

        var file = FileState();
        file.ActiveProfile!.Name.Should().Be("two");
        file.GetByName("one")!.Environment!.Url.Should().Be(ProdUrl);
    }

    /// <summary>And the other way round: the stale side changed the environment, the other side the active profile.</summary>
    [Fact]
    public async Task ASaveFromAStaleCollection_KeepsAnAuthSelectMadeMeanwhile()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        var stale = await daemon.LoadAsync();

        var cliCollection = await cli.LoadAsync();
        cliCollection.SetActiveByName("two");
        await cli.SaveAsync(cliCollection);

        stale.GetByName("one")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
        await daemon.SaveAsync(stale);

        var file = FileState();
        file.ActiveProfile!.Name.Should().Be("two", "the CLI's auth select must survive the daemon's save");
        file.GetByName("one")!.Environment!.Url.Should().Be(ProdUrl);
    }

    /// <summary>A long-lived store sees another store's change on its next load, with no restart and no ClearCache.</summary>
    [Fact]
    public async Task ALongLivedStore_SeesAnotherStoresChange_OnItsNextLoad()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        var before = await daemon.LoadAsync();
        before.ActiveProfile!.Name.Should().Be("one");
        (await daemon.LoadAsync()).Should().BeSameAs(before, "an unchanged file is served from the cache");

        var cliCollection = await cli.LoadAsync();
        cliCollection.SetActiveByName("two");
        await cli.SaveAsync(cliCollection);

        (await daemon.LoadAsync()).ActiveProfile!.Name.Should().Be("two");
        daemon.Load().ActiveProfile!.Name.Should().Be("two");
    }

    /// <summary>
    /// Two stores each add profiles concurrently from collections they loaded (as two <c>auth create</c> runs do): every
    /// profile survives, under distinct indexes, though both computed the same next index.
    /// </summary>
    [Fact]
    public async Task ConcurrentAddsFromTwoStores_LoseNeither()
    {
        using var a = new ProfileStore(_path);
        using var b = new ProfileStore(_path);
        const int perStore = 15;

        async Task AddMany(ProfileStore store, string prefix)
        {
            for (var i = 0; i < perStore; i++)
            {
                var collection = await store.LoadAsync();
                collection.Add(new AuthProfile { Name = $"{prefix}{i}", Username = $"{prefix}{i}@contoso.com" });
                await Task.Yield();
                await store.SaveAsync(collection);
            }
        }

        await Task.WhenAll(Task.Run(() => AddMany(a, "a")), Task.Run(() => AddMany(b, "b")));

        var file = FileState();
        file.Profiles.Select(p => p.Name).Should().BeEquivalentTo(
            Enumerable.Range(0, perStore).SelectMany(i => new[] { $"a{i}", $"b{i}" }));
        file.Profiles.Select(p => p.Index).Should().OnlyHaveUniqueItems();
        file.Profiles.Should().OnlyContain(p => p.Username == p.Name + "@contoso.com", "a profile is never mixed with another");
    }

    /// <summary>Two stores update different profiles concurrently through UpdateProfileAsync: no update is lost.</summary>
    [Fact]
    public async Task ConcurrentProfileUpdatesFromTwoStores_LoseNeither()
    {
        await SeedAsync();
        using var a = new ProfileStore(_path);
        using var b = new ProfileStore(_path);
        const int rounds = 25;

        await Task.WhenAll(
            Task.Run(async () =>
            {
                for (var i = 1; i <= rounds; i++)
                    await a.UpdateProfileAsync("one", p => p.Puid = i.ToString());
            }),
            Task.Run(async () =>
            {
                for (var i = 1; i <= rounds; i++)
                {
                    var c = await b.LoadAsync();
                    c.GetByName("two")!.Environment = EnvironmentInfo.Create($"https://org{i}.crm.dynamics.com", $"Org {i}");
                    await b.SaveAsync(c);
                }
            }));

        var file = FileState();
        file.GetByName("one")!.Puid.Should().Be(rounds.ToString());
        file.GetByName("two")!.Environment!.Url.Should().Be($"https://org{rounds}.crm.dynamics.com");
    }

    /// <summary>A profile deleted by one store stays deleted when another saves a stale copy that changed it.</summary>
    [Fact]
    public async Task AProfileDeletedMeanwhile_IsNotBroughtBack_ByAStaleSave()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        var stale = await daemon.LoadAsync();

        var cliCollection = await cli.LoadAsync();
        cliCollection.RemoveByName("two");
        await cli.SaveAsync(cliCollection);

        stale.GetByName("two")!.LastUsedAt = DateTimeOffset.UtcNow;
        stale.GetByName("one")!.Name = "renamed";
        await daemon.SaveAsync(stale);

        var file = FileState();
        file.Profiles.Select(p => p.Name).Should().Equal("renamed");
    }

    /// <summary>
    /// The sign-in identity of a profile is taken whole from one side: a stale copy that changed the user does not keep
    /// the other side's account id, and one that changed nothing of it keeps the other side's new identity whole.
    /// </summary>
    [Fact]
    public async Task TheSignInIdentity_IsNeverMixedFromTwoSides()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        var stale = await daemon.LoadAsync();

        var cliCollection = await cli.LoadAsync();
        var cliOne = cliCollection.GetByName("one")!;
        cliOne.HomeAccountId = "cli-account";
        cliOne.TenantId = "cli-tenant";
        await cli.SaveAsync(cliCollection);

        stale.GetByName("one")!.Username = "other@contoso.com";
        await daemon.SaveAsync(stale);

        var one = FileState().GetByName("one")!;
        one.Username.Should().Be("other@contoso.com");
        one.HomeAccountId.Should().BeNull("the identity comes whole from the side that changed the user");
        one.TenantId.Should().BeNull();

        // A stale copy that changed only a non-identity field keeps the file's identity whole.
        using var third = new ProfileStore(_path);
        var thirdStale = await third.LoadAsync();
        var c = await cli.LoadAsync();
        c.GetByName("one")!.Username = "new@contoso.com";
        c.GetByName("one")!.HomeAccountId = "new-account";
        await cli.SaveAsync(c);
        thirdStale.GetByName("one")!.LastUsedAt = DateTimeOffset.UtcNow;
        await third.SaveAsync(thirdStale);

        one = FileState().GetByName("one")!;
        one.Username.Should().Be("new@contoso.com");
        one.HomeAccountId.Should().Be("new-account");
        one.LastUsedAt.Should().NotBeNull();
    }

    // ---- #2001: an unreadable file is never deleted ------------------------------------------------------------------

    public static TheoryData<string> UnreadableFiles => new()
    {
        "",
        "   \n",
        "{\n  \"version\": 2,\n  \"activeProfileIndex\": 1,\n  \"profiles\": [\n    {\n      \"index\": 1,\n      \"name\": \"one\"",
        "not json at all",
        "[]",
        "{ \"version\": 2, \"profiles\": \"not a list\" }",
        "{ \"version\": 2, \"profiles\": [ { \"index\": \"one\" } ] }",
    };

    [Theory]
    [MemberData(nameof(UnreadableFiles))]
    public async Task AnUnreadableFile_FailsTheLoad_AndStaysOnDiskUnchanged(string content)
    {
        await File.WriteAllTextAsync(_path, content);
        using var store = new ProfileStore(_path);

        var failure = (await FluentActions.Awaiting(() => store.LoadAsync())
            .Should().ThrowAsync<ProfilesFileException>()).Which;
        FluentActions.Invoking(() => store.Load()).Should().Throw<ProfilesFileException>();

        failure.ErrorCode.Should().Be("Validation.ProfilesFileInvalid").And.Be(ProfilesFileException.Code);
        failure.FilePath.Should().Be(Path.GetFullPath(_path));
        failure.Message.Should().Contain(Path.GetFullPath(_path))
            .And.Contain("has not changed or deleted it")
            .And.Contain("by hand")
            .And.Contain("ppds auth create");
        failure.Message.Should().NotContain("   at ", "no stack trace in the message").And.NotContain("Exception");
        Regex.IsMatch(failure.Message, "[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}").Should().BeFalse("no GUID in the message");

        File.Exists(_path).Should().BeTrue("a file PPDS cannot read is never deleted");
        (await File.ReadAllTextAsync(_path)).Should().Be(content);
    }

    /// <summary>No change writes over a file that cannot be read, whether from a stale collection or a fresh update.</summary>
    [Fact]
    public async Task AnUnreadableFile_IsNotWrittenOver_ByASaveOrAnUpdate()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        const string broken = "{ \"version\": 2, \"profiles\": [ { \"index\": 1";
        await File.WriteAllTextAsync(_path, broken);

        collection.SetActiveByName("two");
        await FluentActions.Awaiting(() => store.SaveAsync(collection)).Should().ThrowAsync<ProfilesFileException>();
        FluentActions.Invoking(() => store.Save(collection)).Should().Throw<ProfilesFileException>();
        await FluentActions.Awaiting(() => store.UpdateProfileAsync("one", p => p.LastUsedAt = DateTimeOffset.UtcNow))
            .Should().ThrowAsync<ProfilesFileException>();

        (await File.ReadAllTextAsync(_path)).Should().Be(broken);
    }

    /// <summary>
    /// A file another writer is part-way through writing in place (an older PPDS version) is read again shortly
    /// before the load gives up, so the finished file is read rather than an error.
    /// </summary>
    [Fact]
    public async Task AFileFinishedShortlyAfterAFailedRead_IsReadOnTheRetry()
    {
        await SeedAsync();
        var whole = await File.ReadAllTextAsync(_path);
        await File.WriteAllTextAsync(_path, whole[..(whole.Length / 2)]);
        using var store = new ProfileStore(_path);

        var load = store.LoadAsync();
        await Task.Delay(20);
        await File.WriteAllTextAsync(_path, whole);

        (await load).Profiles.Should().HaveCount(2);
    }

    /// <summary>Only a file that parses and is positively v1 takes the v1 path, which still deletes it.</summary>
    [Fact]
    public async Task APositivelyV1File_IsStillDeleted_AndTheLoadIsEmpty()
    {
        await File.WriteAllTextAsync(_path, """{ "version": 1, "profiles": [] }""");
        using var store = new ProfileStore(_path);

        (await store.LoadAsync()).Count.Should().Be(0);
        File.Exists(_path).Should().BeFalse();
    }

    // ---- #2001: atomic saves -----------------------------------------------------------------------------------------

    /// <summary>
    /// Loads through another store, and raw reads of the file by any other program, overlap a stream of saves: every
    /// read parses and holds a whole collection; no temporary file is left behind.
    /// </summary>
    [Fact]
    public async Task LoadsThatOverlapSaves_NeverSeeAPartialFile()
    {
        using var writer = new ProfileStore(_path);
        using var reader = new ProfileStore(_path);
        var seed = new ProfileCollection();
        for (var i = 0; i < 20; i++)
            seed.Add(new AuthProfile { Name = $"p{i}", Username = new string('u', 300) });
        await writer.SaveAsync(seed);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var writes = Task.Run(async () =>
        {
            var i = 0;
            while (!stop.IsCancellationRequested)
            {
                var c = await writer.LoadAsync();
                c.GetByName("p0")!.Username = new string((char)('a' + i++ % 26), 300 + i % 700);
                await writer.SaveAsync(c);
                // The lock is not fair (waiters poll): a writer that never paused could starve the reader. No PPDS
                // process saves in a loop; a short pause stands for the time between two user actions.
                await Task.Delay(2);
            }
        });

        var storeLoads = 0;
        var rawReads = 0;
        while (!stop.IsCancellationRequested)
        {
            (await reader.LoadAsync()).Profiles.Should().HaveCount(20);
            storeLoads++;

            string json;
            try { json = File.ReadAllText(_path); }
            catch (IOException) { continue; } // Windows: the file is being replaced at this instant
            FluentActions.Invoking(() => JsonDocument.Parse(json).Dispose())
                .Should().NotThrow("a reader sees the old or the new file, never part of one");
            rawReads++;
        }

        await writes;
        storeLoads.Should().BeGreaterThan(10);
        rawReads.Should().BeGreaterThan(10);
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty("no temporary file is left behind");
        File.Exists(_path).Should().BeTrue();
    }

    /// <summary>On Linux and macOS a save keeps the file's permissions (a rename would otherwise give it the default ones).</summary>
    [Fact]
    public async Task ASave_KeepsTheFilesPermissions()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows has no Unix file mode.

        await SeedAsync();
        File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var store = new ProfileStore(_path);
        var c = await store.LoadAsync();
        c.SetActiveByName("two");
        await store.SaveAsync(c);

        File.GetUnixFileMode(_path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // ---- the cross-process lock ---------------------------------------------------------------------------------------

    /// <summary>
    /// A lock held elsewhere for longer than the timeout: the save gives up with a TimeoutException that says what
    /// happened, and nothing is written. Once the holder lets go the next save succeeds. The lock file stays.
    /// </summary>
    [Fact]
    public async Task ALockHeldElsewhere_TimesOutAndWritesNothing_ThenSucceedsOnceReleased()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path) { LockTimeout = TimeSpan.FromMilliseconds(300) };
        var c = await store.LoadAsync();
        c.SetActiveByName("two");
        var before = await File.ReadAllTextAsync(_path);

        using (new FileStream(store.LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            (await FluentActions.Awaiting(() => store.SaveAsync(c)).Should().ThrowAsync<TimeoutException>())
                .Which.Message.Should().Contain("profiles lock").And.Contain("were not read or changed");
            await FluentActions.Awaiting(() => store.LoadAsync()).Should().ThrowAsync<TimeoutException>();
            (await File.ReadAllTextAsync(_path)).Should().Be(before);
        }

        await store.SaveAsync(c);
        FileState().ActiveProfile!.Name.Should().Be("two");
        File.Exists(store.LockFilePath).Should().BeTrue("the lock file is never deleted");
    }

    /// <summary>
    /// A process that dies holding the lock: the operating system releases it, so the next save does not wait. Uses
    /// the <c>flock</c> tool, which takes the same lock .NET takes on Linux; elsewhere the test has nothing to run.
    /// </summary>
    [Fact]
    public async Task ALockLeftByAKilledProcess_IsReleasedAtOnce()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/flock"))
            return;

        await SeedAsync();
        using var store = new ProfileStore(_path) { LockTimeout = TimeSpan.FromMilliseconds(300) };
        var c = await store.LoadAsync();
        c.SetActiveByName("two");

        using var holder = Process.Start(new ProcessStartInfo("/usr/bin/flock", new[] { store.LockFilePath, "sleep", "60" })
        {
            UseShellExecute = false
        })!;
        try
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                try
                {
                    using (new FileStream(store.LockFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    await Task.Delay(20); // not taken yet
                }
                catch (IOException)
                {
                    break; // the other process holds it
                }
            }

            await FluentActions.Awaiting(() => store.SaveAsync(c)).Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            holder.WaitForExit();
        }

        // Within the same 300 ms timeout that failed while the process lived: the lock is free again.
        await store.SaveAsync(c);
        FileState().ActiveProfile!.Name.Should().Be("two");
    }

    /// <summary>A load of a folder that does not exist creates nothing, as before.</summary>
    [Fact]
    public async Task ALoadWithNoFolder_CreatesNothing()
    {
        var missing = Path.Combine(_dir, "absent", "profiles.json");
        using var store = new ProfileStore(missing);

        (await store.LoadAsync()).Count.Should().Be(0);
        Directory.Exists(Path.GetDirectoryName(missing)).Should().BeFalse();
    }
}
