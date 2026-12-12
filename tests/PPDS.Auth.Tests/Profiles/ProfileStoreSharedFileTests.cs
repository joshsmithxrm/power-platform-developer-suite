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

    /// <summary>
    /// A profile deleted by one store stays deleted when another saves a stale copy that did not touch it; a stale copy
    /// that changed it is refused and writes nothing, rather than having its change silently dropped.
    /// </summary>
    [Fact]
    public async Task AProfileDeletedMeanwhile_IsNotBroughtBack_ByAStaleSave()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var editorStore = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        var stale = await daemon.LoadAsync();
        var editor = await editorStore.LoadAsync();

        await cli.SaveAsync(await DeleteAsync(cli, "two"));

        stale.GetByName("one")!.Name = "renamed";
        await daemon.SaveAsync(stale);
        FileState().Profiles.Select(p => p.Name).Should().Equal("renamed");

        var before = await File.ReadAllTextAsync(_path);
        editor.GetByName("two")!.LastUsedAt = DateTimeOffset.UtcNow;
        (await FluentActions.Awaiting(() => editorStore.SaveAsync(editor)).Should().ThrowAsync<ProfileConflictException>())
            .Which.ErrorCode.Should().Be("Profile.ChangedElsewhere");
        (await File.ReadAllTextAsync(_path)).Should().Be(before, "nothing is written");
    }

    /// <summary>
    /// The sign-in identity of a profile is taken whole from one side. Another process filling in identity fields the
    /// profile did not have yet (a sign-in) is the same profile: a stale copy that changed only a non-identity field
    /// keeps the file's identity whole. A stale copy that changed the identity while the file's changed too is refused.
    /// </summary>
    [Fact]
    public async Task TheSignInIdentity_IsNeverMixedFromTwoSides()
    {
        await SeedAsync();
        using var daemon = new ProfileStore(_path);
        using var cli = new ProfileStore(_path);
        using var third = new ProfileStore(_path);
        var stale = await daemon.LoadAsync();
        var thirdStale = await third.LoadAsync();

        var cliCollection = await cli.LoadAsync();
        var cliOne = cliCollection.GetByName("one")!;
        cliOne.HomeAccountId = "cli-account";
        cliOne.TenantId = "cli-tenant";
        await cli.SaveAsync(cliCollection);

        // Changed only a non-identity field: the file's identity is kept whole.
        thirdStale.GetByName("one")!.LastUsedAt = DateTimeOffset.UtcNow;
        await third.SaveAsync(thirdStale);
        var one = FileState().GetByName("one")!;
        one.HomeAccountId.Should().Be("cli-account");
        one.TenantId.Should().Be("cli-tenant");
        one.LastUsedAt.Should().NotBeNull();

        // Changed the user while the file's identity changed too: refused, the file's identity stays whole.
        var before = await File.ReadAllTextAsync(_path);
        stale.GetByName("one")!.Username = "other@contoso.com";
        await FluentActions.Awaiting(() => daemon.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>();
        (await File.ReadAllTextAsync(_path)).Should().Be(before);
    }

    private static async Task<ProfileCollection> DeleteAsync(ProfileStore store, string name)
    {
        var collection = await store.LoadAsync();
        collection.RemoveByName(name);
        return collection;
    }

    // ---- #1828: a change made against one profile is never applied to another ----------------------------------------

    /// <summary>
    /// Alice's profile <c>work</c> is at index 2. A long-lived process (B) loads it. Another process (A) deletes it and
    /// creates <c>work</c> for Bob, which gets index 2 again. Returns B's stale copy and B's store.
    /// </summary>
    private async Task<(ProfileStore B, ProfileCollection Stale)> RecreateWorkForBobAsync()
    {
        using (var seed = new ProfileStore(_path))
        {
            var collection = new ProfileCollection();
            collection.Add(new AuthProfile { Name = "home", Username = "alice@contoso.com", ObjectId = "oid-alice", TenantId = "tid-alice" });
            collection.Add(new AuthProfile
            {
                Name = "work", Username = "alice@contoso.com", ObjectId = "oid-alice", TenantId = "tid-alice",
                HomeAccountId = "oid-alice.tid-alice", CreatedAt = DateTimeOffset.UtcNow.AddDays(-30)
            }, setAsActive: true);
            await seed.SaveAsync(collection);
        }

        var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();

        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.RemoveByName("work");
            collection.Add(new AuthProfile
            {
                Name = "work", Username = "bob@fabrikam.com", ObjectId = "oid-bob", TenantId = "tid-bob",
                HomeAccountId = "oid-bob.tid-bob"
            }, setAsActive: true);
            collection.GetByName("work")!.Index.Should().Be(2, "indexes are reused");
            await a.SaveAsync(collection);
        }

        return (b, stale);
    }

    private void BobsProfileIsIntact()
    {
        var work = FileState().GetByIndex(2)!;
        work.Name.Should().Be("work");
        work.Username.Should().Be("bob@fabrikam.com");
        work.ObjectId.Should().Be("oid-bob");
        work.TenantId.Should().Be("tid-bob");
        work.HomeAccountId.Should().Be("oid-bob.tid-bob", "Alice's cached account must never be written onto Bob's profile");
        work.Environment.Should().BeNull("an environment chosen for Alice's profile must never land on Bob's");
    }

    /// <summary>
    /// The sign-in callback of a connecting command (it records the account id and the time on the profile it loaded):
    /// after the profile was deleted and re-created for another account at the same index, it is refused and writes
    /// nothing. Before, it wrote Alice's account id onto Bob's profile, so a profile shown as Bob signed in as Alice.
    /// </summary>
    [Fact]
    public async Task TheSignInCallback_DoesNotWriteAnOldAccountOntoAProfileRecreatedAtTheSameIndex()
    {
        var (b, stale) = await RecreateWorkForBobAsync();
        using var _ = b;
        var before = await File.ReadAllTextAsync(_path);
        var loaded = stale.GetByName("work")!;

        await FluentActions.Awaiting(() => b.UpdateProfileAsync(loaded, profile =>
        {
            profile.HomeAccountId = loaded.HomeAccountId;
            profile.LastUsedAt = DateTimeOffset.UtcNow;
        })).Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllTextAsync(_path)).Should().Be(before, "nothing is written");
        BobsProfileIsIntact();
    }

    /// <summary>The same callback after another process replaced the profile's identity in place (same index, same creation time).</summary>
    [Fact]
    public async Task TheSignInCallback_DoesNotWriteAnOldAccountOntoAProfileWhoseIdentityWasReplaced()
    {
        await SeedAsync();
        using var b = new ProfileStore(_path);
        var loaded = (await b.LoadAsync()).GetByName("one")!;

        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            var one = collection.GetByName("one")!;
            one.Username = "bob@fabrikam.com";
            one.HomeAccountId = "oid-bob.tid-bob";
            await a.SaveAsync(collection);
        }

        var before = await File.ReadAllTextAsync(_path);
        await FluentActions.Awaiting(() => b.UpdateProfileAsync(loaded, profile => profile.HomeAccountId = "oid-alice.tid-alice"))
            .Should().ThrowAsync<ProfileConflictException>();
        (await File.ReadAllTextAsync(_path)).Should().Be(before);
    }

    /// <summary>The callback on the profile it loaded, still there: it is updated, and another process's change to it is kept.</summary>
    [Fact]
    public async Task TheSignInCallback_UpdatesTheProfileItLoaded_WhenItIsStillThere()
    {
        await SeedAsync();
        using var b = new ProfileStore(_path);
        var loaded = (await b.LoadAsync()).GetByName("one")!;
        loaded.Username = "one@contoso.com"; // as a sign-in sets it in memory

        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.GetByName("one")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
            collection.GetByName("one")!.TenantId = "tid-one"; // filled in by a sign-in elsewhere: the same profile
            await a.SaveAsync(collection);
        }

        (await b.UpdateProfileAsync(loaded, profile => profile.HomeAccountId = "oid-one.tid-one")).Should().BeTrue();
        var one = FileState().GetByName("one")!;
        one.HomeAccountId.Should().Be("oid-one.tid-one");
        one.Environment!.Url.Should().Be(ProdUrl);
    }

    /// <summary>
    /// A stale copy saves an environment choice for the profile it loaded, which was re-created for another account at
    /// the same index meanwhile: refused, and Bob's profile does not get the environment chosen for Alice's.
    /// </summary>
    [Fact]
    public async Task AStaleEnvironmentChoice_IsNotAppliedToAProfileRecreatedAtTheSameIndex()
    {
        var (b, stale) = await RecreateWorkForBobAsync();
        using var _ = b;
        var before = await File.ReadAllTextAsync(_path);

        stale.GetByName("work")!.Environment = EnvironmentInfo.Create("https://alice-picked.crm.dynamics.com", "Alice's");
        var conflict = (await FluentActions.Awaiting(() => b.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>()).Which;
        conflict.ErrorCode.Should().Be(ProfileConflictException.Code);
        conflict.Message.Should().Contain("[2] work").And.Contain(Path.GetFullPath(_path)).And.Contain("Run the command again");
        FluentActions.Invoking(() => b.Save(stale)).Should().Throw<ProfileConflictException>();

        (await File.ReadAllTextAsync(_path)).Should().Be(before, "nothing is written");
        BobsProfileIsIntact();
    }

    /// <summary>
    /// A stale copy saves a new cached account id (as environment discovery does after a sign-in) for the profile it
    /// loaded, re-created for another account meanwhile: refused, and Alice's identity is not written back over Bob's.
    /// </summary>
    [Fact]
    public async Task AStaleAccountIdChange_DoesNotWriteTheOldIdentityBackOverAProfileRecreatedAtTheSameIndex()
    {
        var (b, stale) = await RecreateWorkForBobAsync();
        using var _ = b;
        var before = await File.ReadAllTextAsync(_path);

        stale.GetByName("work")!.HomeAccountId = "oid-alice.tid-alice-refreshed";
        await FluentActions.Awaiting(() => b.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllTextAsync(_path)).Should().Be(before, "nothing is written");
        BobsProfileIsIntact();
    }

    /// <summary>A stale copy that did not touch the re-created profile saves its own change, and Bob's profile is kept.</summary>
    [Fact]
    public async Task AStaleSaveThatDidNotTouchTheRecreatedProfile_KeepsIt()
    {
        var (b, stale) = await RecreateWorkForBobAsync();
        using var _ = b;

        stale.GetByName("home")!.Environment = EnvironmentInfo.Create(DevUrl, "Dev");
        await b.SaveAsync(stale);

        FileState().GetByName("home")!.Environment!.Url.Should().Be(DevUrl);
        BobsProfileIsIntact();
        FileState().ActiveProfile!.Username.Should().Be("bob@fabrikam.com");
    }

    /// <summary>
    /// The mirror case: process A selects <c>two</c>; process B, which loaded earlier with <c>one</c> active, deletes
    /// <c>two</c>. B's save is refused and writes nothing, so the active profile never points at no profile (and the next
    /// profile created under index 2 does not become active unselected). B's retry, from a fresh load, succeeds.
    /// </summary>
    [Fact]
    public async Task AStaleDeleteOfTheProfileAnotherProcessMadeActive_IsRefused()
    {
        await SeedAsync();
        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.SetActiveByName("two");
            await a.SaveAsync(collection);
        }

        var before = await File.ReadAllTextAsync(_path);
        stale.RemoveByName("two");
        await FluentActions.Awaiting(() => b.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>()
            .WithMessage("*[2] two*made active by another process*");
        FluentActions.Invoking(() => b.Save(stale)).Should().Throw<ProfileConflictException>();
        (await File.ReadAllTextAsync(_path)).Should().Be(before, "nothing is written");
        FileState().ActiveProfile!.Name.Should().Be("two");

        await b.SaveAsync(await DeleteAsync(b, "two"));
        var file = FileState();
        file.Profiles.Select(p => p.Name).Should().Equal("one");
        file.ActiveProfile!.Name.Should().Be("one");
    }

    /// <summary>A stale delete of a profile that is not the active one still succeeds, and keeps the active profile.</summary>
    [Fact]
    public async Task AStaleDeleteOfAProfileThatIsNotActive_Succeeds()
    {
        await SeedAsync();
        using (var seed = new ProfileStore(_path))
        {
            var collection = await seed.LoadAsync();
            collection.Add(new AuthProfile { Name = "three", Username = "three@contoso.com" });
            await seed.SaveAsync(collection);
        }

        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.SetActiveByName("two");
            await a.SaveAsync(collection);
        }

        stale.RemoveByName("three");
        await b.SaveAsync(stale);

        var file = FileState();
        file.Profiles.Select(p => p.Name).Should().Equal("one", "two");
        file.ActiveProfile!.Name.Should().Be("two");
    }

    /// <summary>
    /// A stale delete of the caller's active profile moves the active pointer to the lowest index in its copy; that is
    /// not a selection, so a profile another process selected meanwhile stays active.
    /// </summary>
    [Fact]
    public async Task AStaleDeleteOfTheActiveProfile_KeepsASelectionAnotherProcessMadeMeanwhile()
    {
        await SeedAsync();
        using (var seed = new ProfileStore(_path))
        {
            var collection = await seed.LoadAsync();
            collection.Add(new AuthProfile { Name = "three", Username = "three@contoso.com" });
            collection.SetActiveByName("two");
            await seed.SaveAsync(collection);
        }

        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.SetActiveByName("three");
            await a.SaveAsync(collection);
        }

        stale.RemoveByName("two");
        stale.ActiveProfile!.Name.Should().Be("one", "the delete moved the caller's copy to the lowest index");
        await b.SaveAsync(stale);

        var file = FileState();
        file.Profiles.Select(p => p.Name).Should().Equal("one", "three");
        file.ActiveProfile!.Name.Should().Be("three");
    }

    /// <summary>Without a selection elsewhere, deleting the active profile still moves the active pointer as usual.</summary>
    [Fact]
    public async Task ADeleteOfTheActiveProfile_WithNoSelectionElsewhere_MovesTheActiveProfile()
    {
        await SeedAsync();
        using (var seed = new ProfileStore(_path))
        {
            var collection = await seed.LoadAsync();
            collection.Add(new AuthProfile { Name = "three", Username = "three@contoso.com" });
            collection.SetActiveByName("two");
            await seed.SaveAsync(collection);
        }

        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.GetByName("three")!.LastUsedAt = DateTimeOffset.UtcNow;
            await a.SaveAsync(collection);
        }

        stale.RemoveByName("two");
        await b.SaveAsync(stale);

        var file = FileState();
        file.Profiles.Select(p => p.Name).Should().Equal("one", "three");
        file.ActiveProfile!.Name.Should().Be("one");
    }

    /// <summary>A stale selection of a profile another process deleted is refused: the active profile never points at nothing.</summary>
    [Fact]
    public async Task AStaleSelectionOfADeletedProfile_IsRefused()
    {
        await SeedAsync();
        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        using (var a = new ProfileStore(_path))
            await a.SaveAsync(await DeleteAsync(a, "two"));
        var before = await File.ReadAllTextAsync(_path);

        stale.SetActiveByName("two");
        await FluentActions.Awaiting(() => b.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllTextAsync(_path)).Should().Be(before);
        FileState().ActiveProfile!.Name.Should().Be("one");
    }

    /// <summary>
    /// Seeds <c>one</c> (active), <c>two</c> and <c>three</c>. <c>two</c>, the profile under test, has a cached account
    /// unless <paramref name="signedIn"/> is false.
    /// </summary>
    private async Task SeedThreeAsync(bool signedIn = true)
    {
        using var seed = new ProfileStore(_path);
        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "one", Username = "one@contoso.com" });
        collection.Add(new AuthProfile
        {
            Name = "two", ApplicationId = "app-two", TenantId = "tid-two",
            HomeAccountId = signedIn ? "oid-two.tid-two" : null, Puid = signedIn ? "puid-two" : null,
            CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Environment = EnvironmentInfo.Create(DevUrl, "Dev")
        });
        collection.Add(new AuthProfile { Name = "three", Username = "three@contoso.com" });
        await seed.SaveAsync(collection);
    }

    private static void DeleteOrRenameTwo(ProfileCollection collection, bool delete)
    {
        if (delete)
            collection.RemoveByName("two").Should().BeTrue();
        else
            collection.GetByName("two")!.Name = "two-renamed";
    }

    private async Task SaveFromAnotherStoreAsync(Action<ProfileCollection> edit)
    {
        using var other = new ProfileStore(_path);
        var collection = await other.LoadAsync();
        edit(collection);
        await other.SaveAsync(collection);
    }

    /// <summary>
    /// A stale delete or rename of a profile whose name, creation time or sign-in fields another process has changed
    /// since is refused and writes nothing. The cached account fields count, and so does a field that was empty before.
    /// </summary>
    [Theory]
    [InlineData(true, "renamed")]
    [InlineData(true, "renamed in case only")]
    [InlineData(true, "account id changed")]
    [InlineData(true, "puid changed")]
    [InlineData(true, "account id recorded")]
    [InlineData(true, "puid recorded")]
    [InlineData(true, "application changed")]
    [InlineData(true, "created again")]
    [InlineData(false, "renamed")]
    [InlineData(false, "renamed in case only")]
    [InlineData(false, "account id changed")]
    [InlineData(false, "puid changed")]
    [InlineData(false, "account id recorded")]
    [InlineData(false, "puid recorded")]
    [InlineData(false, "application changed")]
    [InlineData(false, "created again")]
    public async Task AStaleDeleteOrRename_OfAProfileThatChangedMeanwhile_IsRefused_AndWritesNothing(bool delete, string change)
    {
        await SeedThreeAsync(signedIn: !change.EndsWith("recorded", StringComparison.Ordinal));
        using var store = new ProfileStore(_path);
        var stale = await store.LoadAsync();

        await SaveFromAnotherStoreAsync(c =>
        {
            var two = c.GetByName("two")!;
            switch (change)
            {
                case "renamed":
                    two.Name = "production";
                    break;
                case "renamed in case only":
                    two.Name = "TWO";
                    break;
                case "account id changed":
                case "account id recorded":
                    two.HomeAccountId = "oid-other.tid-other";
                    break;
                case "puid changed":
                case "puid recorded":
                    two.Puid = "puid-other";
                    break;
                case "application changed":
                    two.ApplicationId = "app-other";
                    break;
                case "created again":
                    var again = two.Clone();
                    again.CreatedAt = two.CreatedAt.AddDays(1);
                    c.RemoveByName("two").Should().BeTrue();
                    c.Add(again);
                    again.Index.Should().Be(2);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change));
            }
        });

        var before = await File.ReadAllBytesAsync(_path);
        DeleteOrRenameTwo(stale, delete);
        (await FluentActions.Awaiting(() => store.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>())
            .Which.Message.Should().Contain("[2] two");
        FluentActions.Invoking(() => store.Save(stale)).Should().Throw<ProfileConflictException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);
    }

    /// <summary>
    /// A stale delete or rename still succeeds when another process changed something else. The file then holds that
    /// change and the caller's.
    /// </summary>
    [Theory]
    [InlineData(true, "nothing")]
    [InlineData(true, "another profile")]
    [InlineData(true, "a new profile")]
    [InlineData(true, "environment")]
    [InlineData(true, "last used")]
    [InlineData(true, "active profile")]
    [InlineData(false, "nothing")]
    [InlineData(false, "another profile")]
    [InlineData(false, "a new profile")]
    [InlineData(false, "environment")]
    [InlineData(false, "last used")]
    [InlineData(false, "active profile")]
    public async Task AStaleDeleteOrRename_KeepsAnUnrelatedChangeMadeMeanwhile(bool delete, string change)
    {
        await SeedThreeAsync();
        using var store = new ProfileStore(_path);
        var stale = await store.LoadAsync();

        await SaveFromAnotherStoreAsync(c =>
        {
            switch (change)
            {
                case "nothing":
                    break;
                case "another profile":
                    c.GetByName("one")!.Name = "one-renamed";
                    c.GetByName("three")!.HomeAccountId = "oid-three.tid-three";
                    break;
                case "a new profile":
                    c.Add(new AuthProfile { Name = "four", Username = "four@contoso.com" });
                    break;
                case "environment":
                    c.GetByName("two")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
                    break;
                case "last used":
                    c.GetByName("two")!.LastUsedAt = DateTimeOffset.UtcNow;
                    break;
                case "active profile":
                    c.SetActiveByName("three");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change));
            }
        });

        var expected = FileState();
        DeleteOrRenameTwo(expected, delete);
        DeleteOrRenameTwo(stale, delete);
        await store.SaveAsync(stale);

        JsonSerializer.Serialize(FileState()).Should().Be(JsonSerializer.Serialize(expected));
    }

    /// <summary>A profile another process deleted meanwhile. Deleting it again succeeds, and renaming it is refused.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStaleDeleteOfAProfileAlreadyDeleted_Succeeds_AndAStaleRenameIsRefused(bool delete)
    {
        await SeedThreeAsync();
        using var store = new ProfileStore(_path);
        var stale = await store.LoadAsync();
        await SaveFromAnotherStoreAsync(c => c.RemoveByName("two").Should().BeTrue());
        var before = await File.ReadAllTextAsync(_path);

        DeleteOrRenameTwo(stale, delete);
        if (delete)
            await store.SaveAsync(stale);
        else
            await FluentActions.Awaiting(() => store.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllTextAsync(_path)).Should().Be(before);
    }

    /// <summary>The file has the same profile under another index, so a stale delete must not report it as deleted.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStaleDeleteOrRename_OfAProfileMovedToAnotherIndex_IsRefused(bool delete)
    {
        await SeedThreeAsync();
        using var store = new ProfileStore(_path);
        var stale = await store.LoadAsync();
        await SaveFromAnotherStoreAsync(c => c.GetByName("two")!.Index = 7);
        var before = await File.ReadAllBytesAsync(_path);

        DeleteOrRenameTwo(stale, delete);
        await FluentActions.Awaiting(() => store.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);
        FileState().GetByIndex(7)!.Name.Should().Be("two");
    }

    /// <summary>
    /// A file that records the active profile by name only: reading it fills in the index in memory, which is not a
    /// selection, so a later unrelated save keeps a selection another process made meanwhile.
    /// </summary>
    [Fact]
    public async Task AFileWithTheActiveProfileByNameOnly_KeepsASelectionMadeMeanwhile()
    {
        await SeedAsync();
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(_path))!.AsObject();
        json.Remove("activeProfileIndex");
        await File.WriteAllTextAsync(_path, json.ToJsonString());

        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        stale.ActiveProfile!.Name.Should().Be("one"); // fills in ActiveProfileIndex in memory

        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.SetActiveByName("two");
            await a.SaveAsync(collection);
        }

        stale.GetByName("one")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
        await b.SaveAsync(stale);

        var file = FileState();
        file.ActiveProfile!.Name.Should().Be("two");
        file.ActiveProfileIndex.Should().Be(2);
        file.GetByName("one")!.Environment!.Url.Should().Be(ProdUrl);
    }

    /// <summary>Two processes creating a profile with the same name: the second is refused, so no two profiles share a name.</summary>
    [Fact]
    public async Task TwoStoresCreatingTheSameName_TheSecondIsRefused()
    {
        await SeedAsync();
        using var a = new ProfileStore(_path);
        using var b = new ProfileStore(_path);
        var first = await a.LoadAsync();
        var second = await b.LoadAsync();

        first.Add(new AuthProfile { Name = "work", Username = "a@contoso.com" });
        await a.SaveAsync(first);
        second.Add(new AuthProfile { Name = "WORK", Username = "b@contoso.com" });
        await FluentActions.Awaiting(() => b.SaveAsync(second)).Should().ThrowAsync<ProfileConflictException>()
            .WithMessage("*two profiles would be named*");

        FileState().Profiles.Count(p => string.Equals(p.Name, "work", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
    }

    /// <summary>
    /// A hand-written file whose profiles have no creation time: the same profile is still the same across reads, so a
    /// stale save of an unrelated change is not taken for a conflict.
    /// </summary>
    [Fact]
    public async Task AProfileWithoutACreationTime_IsStillTheSameProfileAcrossReads()
    {
        await File.WriteAllTextAsync(_path, """
            { "version": 2, "activeProfileIndex": 1, "activeProfile": "one",
              "profiles": [ { "index": 1, "name": "one", "authMethod": "interactiveBrowser", "username": "one@contoso.com" } ] }
            """);
        using var b = new ProfileStore(_path);
        var stale = await b.LoadAsync();
        var loaded = stale.GetByName("one")!;

        using (var a = new ProfileStore(_path))
        {
            var collection = await a.LoadAsync();
            collection.GetByName("one")!.LastUsedAt = DateTimeOffset.UtcNow;
            await a.SaveAsync(collection);
        }

        stale.GetByName("one")!.Environment = EnvironmentInfo.Create(DevUrl, "Dev");
        await b.SaveAsync(stale);
        (await b.UpdateProfileAsync(loaded, p => p.HomeAccountId = "x")).Should().BeTrue();

        var one = FileState().GetByName("one")!;
        one.Environment!.Url.Should().Be(DevUrl);
        one.LastUsedAt.Should().NotBeNull();
        one.HomeAccountId.Should().Be("x");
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

    /// <summary>
    /// A file that declares version 2 is never taken for v1, whatever else it holds: a stray <c>activeIndex</c> (one word
    /// from the real <c>activeProfileIndex</c>) is ignored and the profiles load; nothing deletes the file.
    /// </summary>
    [Fact]
    public async Task AVersion2FileWithAStrayActiveIndex_LoadsAndIsNeverDeleted()
    {
        await SeedAsync();
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(_path))!.AsObject();
        json["activeIndex"] = 1;
        var content = json.ToJsonString();
        await File.WriteAllTextAsync(_path, content);

        using var store = new ProfileStore(_path);
        (await store.LoadAsync()).Profiles.Should().HaveCount(2);
        store.Load().Profiles.Should().HaveCount(2);
        using (var other = new ProfileStore(_path))
            (await other.UpdateProfileAsync("one", p => p.LastUsedAt = DateTimeOffset.UtcNow)).Should().BeTrue();

        File.Exists(_path).Should().BeTrue("a file that declares version 2 is never deleted as v1");
        FileState().Profiles.Should().HaveCount(2);
    }

    /// <summary>A file that declares version 2 but has the v1 layout is unreadable: an error, and the file stays unchanged.</summary>
    [Theory]
    [InlineData("""{ "version": 2, "profiles": {} }""")]
    [InlineData("""{ "version": 2, "activeIndex": 1, "profiles": { "one": { "name": "one" } } }""")]
    [InlineData("""{ "version": 3, "activeIndex": 1 }""")]
    public async Task AVersion2FileWithTheV1Layout_IsUnreadable_AndNeverDeleted(string content)
    {
        await File.WriteAllTextAsync(_path, content);
        using var store = new ProfileStore(_path);

        if (content.Contains("\"profiles\""))
        {
            await FluentActions.Awaiting(() => store.LoadAsync()).Should().ThrowAsync<ProfilesFileException>();
            await FluentActions.Awaiting(() => store.UpdateProfileAsync("one", p => p.LastUsedAt = DateTimeOffset.UtcNow))
                .Should().ThrowAsync<ProfilesFileException>();
        }
        else
        {
            (await store.LoadAsync()).Profiles.Should().BeEmpty();
        }

        File.Exists(_path).Should().BeTrue();
        (await File.ReadAllTextAsync(_path)).Should().Be(content);
    }

    /// <summary>A load works in a folder this user cannot write (a load takes no lock and creates no lock file).</summary>
    [Fact]
    public async Task ALoadInAReadOnlyFolder_Works()
    {
        if (OperatingSystem.IsWindows())
            return; // Unix folder permissions.

        await SeedAsync();
        File.Delete(_path + ".lock");
        var mode = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var store = new ProfileStore(_path);
            (await store.LoadAsync()).Profiles.Should().HaveCount(2);
            store.Load().Profiles.Should().HaveCount(2);
            File.Exists(_path + ".lock").Should().BeFalse();
        }
        finally
        {
            File.SetUnixFileMode(_dir, mode);
        }
    }

    /// <summary>A profiles file that is a symbolic link stays a link; the file it points at gets the new content.</summary>
    [Fact]
    public async Task ASaveThroughASymbolicLink_KeepsTheLink()
    {
        var targetDir = Path.Combine(_dir, "dotfiles");
        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, "profiles.json");
        using (var seed = new ProfileStore(target))
        {
            var collection = new ProfileCollection();
            collection.Add(new AuthProfile { Name = "one" });
            collection.Add(new AuthProfile { Name = "two" });
            await seed.SaveAsync(collection);
        }

        try
        {
            File.CreateSymbolicLink(_path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to create links: nothing to test.
        }

        using var store = new ProfileStore(_path);
        var c = await store.LoadAsync();
        c.SetActiveByName("two");
        await store.SaveAsync(c);

        new FileInfo(_path).LinkTarget.Should().NotBeNull("the link is kept");
        using var direct = new ProfileStore(target);
        direct.Load().ActiveProfile!.Name.Should().Be("two");
        Directory.GetFiles(targetDir, "*.tmp").Should().BeEmpty();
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
    /// A lock held elsewhere for longer than the timeout: the save gives up with a ProfileStoreLockException (code Profile.Locked) that says what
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
            var locked = (await FluentActions.Awaiting(() => store.SaveAsync(c)).Should()
                .ThrowAsync<ProfileStoreLockException>()).Which;
            locked.ErrorCode.Should().Be("Profile.Locked");
            locked.FilePath.Should().Be(Path.GetFullPath(_path));
            locked.Message.Should().Contain("profiles lock").And.Contain("were not read or changed");
            (await File.ReadAllTextAsync(_path)).Should().Be(before);

            // A load takes no lock, so it does not wait for a writer.
            using var reader = new ProfileStore(_path) { LockTimeout = TimeSpan.FromMilliseconds(300) };
            (await reader.LoadAsync()).ActiveProfile!.Name.Should().Be("one");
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

            await FluentActions.Awaiting(() => store.SaveAsync(c)).Should().ThrowAsync<ProfileStoreLockException>();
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

    // ---- #1828: one lock for a linked profiles file --------------------------------------------------------------------

    /// <summary>
    /// The two seeded profiles in <c>dotfiles/profiles.json</c>, reached from the store's path through two links (the
    /// second one relative). Returns the path of the real file.
    /// </summary>
    private async Task<string> SeedBehindTwoLinksAsync()
    {
        await SeedAsync();
        File.Delete(_path + ".lock");
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "dotfiles")).FullName, "profiles.json");
        File.Move(_path, target);

        var middle = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "links")).FullName, "profiles.json");
        File.CreateSymbolicLink(middle, Path.Combine("..", "dotfiles", "profiles.json"));
        File.CreateSymbolicLink(_path, middle);
        return target;
    }

    /// <summary>
    /// A store on the real file holds the lock (its update is stopped half-way). Every change through the link waits for
    /// that same lock and gives up, then succeeds once the lock is free.
    /// </summary>
    [ProfileLinkFact]
    public async Task AChangeThroughALinkChain_WaitsForTheLockOfTheRealFile()
    {
        var target = await SeedBehindTwoLinksAsync();
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var direct = new ProfileStore(target);
        using var linked = new ProfileStore(_path) { LockTimeout = TimeSpan.FromMilliseconds(100) };
        var collection = await linked.LoadAsync();
        collection.SetActiveByName("two");

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holding = Task.Run(() => direct.UpdateProfileAsync("one", p =>
        {
            p.Puid = "direct";
            entered.Set();
            release.Wait();
        }));
        try
        {
            entered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            await FluentActions.Awaiting(() => linked.SaveAsync(collection)).Should().ThrowAsync<ProfileStoreLockException>();
            FluentActions.Invoking(() => linked.Save(collection)).Should().Throw<ProfileStoreLockException>();
            await FluentActions.Awaiting(() => linked.UpdateProfileAsync("two", p => p.Puid = "linked"))
                .Should().ThrowAsync<ProfileStoreLockException>();
            FluentActions.Invoking(() => linked.Delete()).Should().Throw<ProfileStoreLockException>();
        }
        finally
        {
            release.Set();
        }

        (await holding).Should().BeTrue();
        await linked.SaveAsync(collection);

        using var fresh = new ProfileStore(target);
        var file = fresh.Load();
        file.ActiveProfile!.Name.Should().Be("two");
        file.GetByName("one")!.Puid.Should().Be("direct");
        new FileInfo(_path).LinkTarget.Should().NotBeNull("the link is kept");
        File.Exists(target + ".lock").Should().BeTrue();
        File.Exists(_path + ".lock").Should().BeFalse("a lock beside the link would not keep out a store on the real file");
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(target).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>Changes through the link and on the real file at the same time lose nothing.</summary>
    [ProfileLinkFact]
    public async Task ConcurrentChangesThroughALinkAndOnTheRealFile_LoseNeither()
    {
        var target = await SeedBehindTwoLinksAsync();
        using var direct = new ProfileStore(target);
        using var linked = new ProfileStore(_path);
        using var start = new Barrier(2);
        const int rounds = 20;

        await Task.WhenAll(
            Task.Run(async () =>
            {
                start.SignalAndWait();
                for (var i = 1; i <= rounds; i++)
                    await direct.UpdateProfileAsync("one", p => p.Puid = (int.Parse(p.Puid ?? "0") + 1).ToString());
            }),
            Task.Run(async () =>
            {
                start.SignalAndWait();
                for (var i = 1; i <= rounds; i++)
                    await linked.UpdateProfileAsync("one", p => p.Puid = (int.Parse(p.Puid ?? "0") + 1).ToString());
            }));

        FileState().GetByName("one")!.Puid.Should().Be((2 * rounds).ToString());
    }

    /// <summary>
    /// The folder is a link too, and the file in it is a relative link with <c>..</c>, which counts from the real folder.
    /// The change reaches the file a read reaches, not one worked out from the path as text.
    /// </summary>
    [ProfileLinkFact]
    public async Task ARelativeLinkInALinkedFolder_IsFollowedFromTheRealFolder()
    {
        await SeedAsync();
        var inner = Directory.CreateDirectory(Path.Combine(_dir, "deep", "inner")).FullName;
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "deep", "dot")).FullName, "profiles.json");
        File.Move(_path, target);
        File.CreateSymbolicLink(Path.Combine(inner, "profiles.json"), Path.Combine("..", "dot", "profiles.json"));
        Directory.CreateSymbolicLink(Path.Combine(_dir, "shared"), inner);

        using var store = new ProfileStore(Path.Combine(_dir, "shared", "profiles.json"));
        var collection = await store.LoadAsync();
        collection.SetActiveByName("two");
        await store.SaveAsync(collection);

        using var direct = new ProfileStore(target);
        direct.Load().ActiveProfile!.Name.Should().Be("two");
        File.Exists(target + ".lock").Should().BeTrue();
        Directory.Exists(Path.Combine(_dir, "dot")).Should().BeFalse();
    }

    /// <summary>Links that lead back to each other fail the change. Neither is replaced by a file or removed.</summary>
    [ProfileLinkFact]
    public async Task ALinkThatCannotBeFollowed_FailsTheChange_AndStays()
    {
        var other = Path.Combine(_dir, "other.json");
        File.CreateSymbolicLink(_path, other);
        File.CreateSymbolicLink(other, _path);
        using var store = new ProfileStore(_path);

        await FluentActions.Awaiting(() => store.SaveAsync(new ProfileCollection())).Should().ThrowAsync<IOException>();
        FluentActions.Invoking(() => store.Save(new ProfileCollection())).Should().Throw<IOException>();
        FluentActions.Invoking(() => store.Delete()).Should().Throw<IOException>();

        new FileInfo(_path).LinkTarget.Should().NotBeNull();
        new FileInfo(other).LinkTarget.Should().NotBeNull();
        Directory.GetFiles(_dir, "*.lock").Should().BeEmpty();
    }

    /// <summary>A link whose file is not there yet reads as no profiles, and a save creates the file behind the link.</summary>
    [ProfileLinkFact]
    public async Task ALinkToAnAbsentFile_IsKept_AndTheSaveCreatesTheFile()
    {
        var target = Path.Combine(_dir, "later", "profiles.json");
        File.CreateSymbolicLink(_path, target);
        using var store = new ProfileStore(_path);
        (await store.LoadAsync()).Count.Should().Be(0);

        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "one" });
        await store.SaveAsync(collection);

        new FileInfo(_path).LinkTarget.Should().NotBeNull();
        using var direct = new ProfileStore(target);
        direct.Load().Profiles.Should().ContainSingle();
    }

    /// <summary>Delete, and the clean-up of a v1 file, remove the link only. The file it points at stays as it is.</summary>
    [ProfileLinkTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingThroughALink_RemovesOnlyTheLink(bool v1)
    {
        var target = await SeedBehindTwoLinksAsync();
        if (v1)
            await File.WriteAllTextAsync(target, """{ "version": 1, "activeIndex": 1, "profiles": {} }""");
        var before = await File.ReadAllTextAsync(target);
        using var store = new ProfileStore(_path);

        if (v1)
            (await store.LoadAsync()).Count.Should().Be(0);
        else
            store.Delete();

        new FileInfo(_path).LinkTarget.Should().BeNull();
        File.Exists(_path).Should().BeFalse();
        (await File.ReadAllTextAsync(target)).Should().Be(before);
    }

    // ---- #2001: only a file that is positively a profiles file is changed or deleted ---------------------------------

    public static TheoryData<string> FilesThatAreNotProfiles => new()
    {
        "",
        "{ \"version\": 2, \"profiles\": [ { \"index\": 1",
        "null",
        "5",
        "\"text\"",
        "[]",
        """{ "name": "another tool", "items": [ 1, 2 ] }""",
        """{ "version": 1, "name": "another tool" }""",
        """{ "version": 2, "name": "another tool" }""",
        """{ "profiles": { "http": { "commandName": "Project" } } }""",
        """{ "profiles": [ { "name": "another tool" } ] }""",
        """{ "version": "2", "activeIndex": 1, "profiles": [] }""",
        """{ "version": "1", "activeIndex": 1, "profiles": {} }""",
        """{ "activeIndex": "1", "profiles": [] }""",
        """{ "version": 1, "profiles": [ { "index": 1, "name": "one" } ] }""",
        """{ "activeIndex": 1, "profiles": [ { "index": 1, "name": "one" } ] }""",
        """{ "version": 1, "activeProfileIndex": 1, "profiles": [] }""",
        """{ "version": 2, "version": 1, "profiles": [] }""",
        """{ "version": 2, "profiles": null }""",
        """{ "version": 2, "profiles": [ null ] }""",
        """{"version":1,"profiles":{"http":{"commandName":"Project"}}}""",
        """{"version":1,"profiles":{"1":{"index":"bad"}}}""",
        """{ "version": 1, "profiles": { "1": { "index": 1.5 } } }""",
        """{ "version": 1, "profiles": { "1": 1 } }""",
        """{ "version": 1, "profiles": { "1": { "index": 1, "name": "one" }, "http": { "commandName": "Project" } } }""",
        """{ "version": 1, "profiles": { "1": { "index": 1, "index": 2 } } }""",
        """{ "activeIndex": 1, "profiles": { "http": { "commandName": "Project" } } }""",
        """{ "profiles": { "1": { "index": 1, "index": 1 } } }""",
        """{"version":2,"profiles":[{"commandName":"Project"}]}""",
        """{ "version": 2, "profiles": [ { "index": 1, "name": "one" }, { "commandName": "Project" } ] }""",
        """{ "version": 2, "profiles": [ { "index": 1, "index": 2, "name": "one" } ] }""",
        """{ "profiles": [ { "index": 1, "index": 1, "name": "one" } ] }""",
    };

    /// <summary>
    /// A load, a save of a whole new collection and a delete (which "clear all" calls before it touches any secret) all
    /// refuse a file that is not positively a profiles file. It keeps its bytes, and no copy or temporary file appears.
    /// </summary>
    [Theory]
    [MemberData(nameof(FilesThatAreNotProfiles))]
    public async Task AFileThatIsNotPositivelyProfiles_IsNeitherWrittenNorDeleted(string content)
    {
        await File.WriteAllTextAsync(_path, content);
        var before = await File.ReadAllBytesAsync(_path);
        using var store = new ProfileStore(_path);
        var replacement = new ProfileCollection();
        replacement.Add(new AuthProfile { Name = "new" });

        FluentActions.Invoking(() => store.Delete()).Should().Throw<ProfilesFileException>()
            .Which.ErrorCode.Should().Be(ProfilesFileException.Code);
        await FluentActions.Awaiting(() => store.SaveAsync(replacement)).Should().ThrowAsync<ProfilesFileException>();
        await FluentActions.Awaiting(() => store.LoadAsync()).Should().ThrowAsync<ProfilesFileException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);
        Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Should().BeEquivalentTo("profiles.json", "profiles.json.lock");
    }

    /// <summary>A file another program holds for itself cannot be read, so it is neither deleted nor written.</summary>
    [Fact]
    public async Task AFileHeldByAnotherProgram_IsNeitherWrittenNorDeleted()
    {
        await SeedAsync();
        var before = await File.ReadAllBytesAsync(_path);
        using var store = new ProfileStore(_path) { LockTimeout = TimeSpan.FromMilliseconds(100) };

        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            FluentActions.Invoking(() => store.Delete()).Should().Throw<IOException>();
            await FluentActions.Awaiting(() => store.SaveAsync(new ProfileCollection())).Should().ThrowAsync<IOException>();
        }

        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);
        Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Should().BeEquivalentTo("profiles.json", "profiles.json.lock");
    }

    /// <summary>Every real v1 form is still recognized. Delete removes it and a save replaces it.</summary>
    [Theory]
    [InlineData("""{ "version": 1, "activeIndex": 1, "profiles": { "1": { "index": 1, "name": "old" } } }""")]
    [InlineData("""{ "version": 1, "profiles": {} }""")]
    [InlineData("""{ "version": 1, "profiles": [] }""")]
    [InlineData("""{ "activeIndex": 1, "profiles": [] }""")]
    [InlineData("""{ "activeIndex": 1, "profiles": {} }""")]
    [InlineData("""{ "version": 1, "profiles": { "1": { "index": 1, "name": "old" } } }""")]
    [InlineData("""{ "profiles": { "1": { "index": 1, "name": "old" } } }""")]
    public async Task AV1File_CanStillBeDeletedAndReplaced(string content)
    {
        using var store = new ProfileStore(_path);
        await File.WriteAllTextAsync(_path, content);
        store.Delete();
        File.Exists(_path).Should().BeFalse();

        await File.WriteAllTextAsync(_path, content);
        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "new" });
        await store.SaveAsync(collection);
        FileState().Profiles.Select(p => p.Name).Should().Equal("new");

        await File.WriteAllTextAsync(_path, content);
        (await store.LoadAsync()).Count.Should().Be(0);
        File.Exists(_path).Should().BeFalse("a load still removes a v1 file");
    }

    /// <summary>Every real v2 form still loads, takes a change and can be deleted.</summary>
    [Theory]
    [InlineData("""{ "version": 2 }""", 0)]
    [InlineData("""{ "version": 2, "profiles": [] }""", 0)]
    [InlineData("""{ "version": 2, "profiles": [ { "index": 1, "name": "one" }, { "index": 3 } ] }""", 2)]
    [InlineData("""{ "profiles": [ { "index": 1, "name": "one" } ] }""", 1)]
    public async Task AV2File_StillLoadsAndCanBeChangedAndDeleted(string content, int count)
    {
        await File.WriteAllTextAsync(_path, content);
        using var store = new ProfileStore(_path);

        var collection = await store.LoadAsync();
        collection.Count.Should().Be(count);
        collection.Add(new AuthProfile { Name = "new" });
        await store.SaveAsync(collection);
        FileState().Count.Should().Be(count + 1);

        store.Delete();
        File.Exists(_path).Should().BeFalse();
    }

    // ---- #1828: two profiles with one index cannot be told apart -----------------------------------------------------

    /// <summary>Gives <c>three</c> the index of <c>two</c> directly in the file, as no save does. Returns the content.</summary>
    private async Task<byte[]> GiveThreeTheIndexOfTwoAsync()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(_path))!;
        json["profiles"]![2]!["index"] = 2;
        await File.WriteAllTextAsync(_path, json.ToJsonString());
        return await File.ReadAllBytesAsync(_path);
    }

    /// <summary>
    /// The file gets a second profile with the same index after (or before) the caller loaded it. A delete or a rename
    /// is refused and the file keeps its bytes.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ADeleteOrRename_OntoAFileWithARepeatedIndex_IsRefused_AndWritesNothing(bool delete, bool loadedBefore)
    {
        await SeedThreeAsync();
        using var store = new ProfileStore(_path);
        var collection = loadedBefore ? await store.LoadAsync() : null;
        var before = await GiveThreeTheIndexOfTwoAsync();
        collection ??= await store.LoadAsync();

        DeleteOrRenameTwo(collection, delete);
        await FluentActions.Awaiting(() => store.SaveAsync(collection)).Should().ThrowAsync<ProfilesFileException>();
        FluentActions.Invoking(() => store.Save(collection)).Should().Throw<ProfilesFileException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);
    }

    /// <summary>An update of one profile is refused before its action runs. Loading and deleting the file still work.</summary>
    [Fact]
    public async Task AFileWithARepeatedIndex_StillLoadsAndCanBeDeleted_ButNoProfileInItIsUpdated()
    {
        await SeedThreeAsync();
        var before = await GiveThreeTheIndexOfTwoAsync();
        using var store = new ProfileStore(_path);
        var loaded = await store.LoadAsync();
        loaded.Profiles.Select(p => p.Name).Should().Equal("one", "two", "three");

        var ran = false;
        await FluentActions.Awaiting(() => store.UpdateProfileAsync("two", _ => ran = true))
            .Should().ThrowAsync<ProfilesFileException>();
        await FluentActions.Awaiting(() => store.UpdateProfileAsync(loaded.GetByName("two")!, _ => ran = true))
            .Should().ThrowAsync<ProfilesFileException>();
        ran.Should().BeFalse();
        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);

        store.Delete();
        File.Exists(_path).Should().BeFalse();
    }

    /// <summary>
    /// The caller loaded a file with a repeated index, which was corrected meanwhile. Its copy does not show which
    /// profile it changed, so the corrected file is not written over.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeFromACopyWithARepeatedIndex_DoesNotWriteOverACorrectedFile(bool delete)
    {
        await SeedThreeAsync();
        var corrected = await File.ReadAllBytesAsync(_path);
        await GiveThreeTheIndexOfTwoAsync();
        using var store = new ProfileStore(_path);
        var stale = await store.LoadAsync();
        await File.WriteAllBytesAsync(_path, corrected);

        DeleteOrRenameTwo(stale, delete);
        await FluentActions.Awaiting(() => store.SaveAsync(stale)).Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(corrected);
    }

    /// <summary>No save or update writes two profiles with one index.</summary>
    [Fact]
    public async Task AChangeThatWouldRepeatAnIndex_IsRefused_AndWritesNothing()
    {
        await SeedAsync();
        var before = await File.ReadAllBytesAsync(_path);
        using var store = new ProfileStore(_path);

        var built = new ProfileCollection();
        built.Profiles.Add(new AuthProfile { Index = 1, Name = "a" });
        built.Profiles.Add(new AuthProfile { Index = 1, Name = "b" });
        await FluentActions.Awaiting(() => store.SaveAsync(built)).Should().ThrowAsync<ProfileConflictException>();

        var loaded = await store.LoadAsync();
        loaded.Profiles.Add(new AuthProfile { Index = 1, Name = "again" });
        await FluentActions.Awaiting(() => store.SaveAsync(loaded)).Should().ThrowAsync<ProfileConflictException>();
        await FluentActions.Awaiting(() => store.UpdateProfileAsync("two", p => p.Index = 1))
            .Should().ThrowAsync<ProfileConflictException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(before);
    }

    // ---- #1828: a rename of the active profile keeps it active -------------------------------------------------------

    private async Task RecordTheActiveProfileByNameOnlyAsync(string name)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(_path))!.AsObject();
        json.Remove("activeProfileIndex");
        json["activeProfile"] = name;
        await File.WriteAllTextAsync(_path, json.ToJsonString());
    }

    /// <summary>
    /// The file records the active profile by name only. A rename writes the new name and adds no index, whether or not
    /// the caller read the active profile first (which fills in the index in memory) or changed the active name itself.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ARenameOfTheActiveProfile_RecordedByNameOnly_KeepsItActive(bool readsActive, bool setsActiveName)
    {
        await SeedAsync();
        await RecordTheActiveProfileByNameOnlyAsync("one");
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        if (readsActive)
            collection.ActiveProfile!.Name.Should().Be("one");
        await SaveFromAnotherStoreAsync(c => c.GetByName("two")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod"));

        collection.GetByName("one")!.Name = "renamed";
        if (setsActiveName)
            collection.ActiveProfileName = "renamed";
        await store.SaveAsync(collection);

        collection.ActiveProfile!.Name.Should().Be("renamed");
        var file = FileState();
        file.ActiveProfileIndex.Should().BeNull("a rename does not change how the active profile is recorded");
        file.ActiveProfileName.Should().Be("renamed");
        file.ActiveProfile!.Index.Should().Be(1);
        file.GetByName("two")!.Environment!.Url.Should().Be(ProdUrl);
    }

    /// <summary>Another process selects <c>two</c> before the rename of the old active profile is saved. Its choice stays.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ARenameOfTheActiveProfile_KeepsASelectionMadeMeanwhile(bool readsActive, bool selectedByNameOnly)
    {
        await SeedAsync();
        await RecordTheActiveProfileByNameOnlyAsync("one");
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        if (readsActive)
            collection.ActiveProfile!.Name.Should().Be("one");
        if (selectedByNameOnly)
            await RecordTheActiveProfileByNameOnlyAsync("two");
        else
            await SaveFromAnotherStoreAsync(c => c.SetActiveByName("two"));

        collection.GetByName("one")!.Name = "renamed";
        await store.SaveAsync(collection);

        var file = FileState();
        file.ActiveProfileName.Should().Be("two");
        file.ActiveProfile!.Index.Should().Be(2);
        file.GetByIndex(1)!.Name.Should().Be("renamed");
    }

    /// <summary>A file that records both the index and the name gets the new name too, so the two agree.</summary>
    [Fact]
    public async Task ARenameOfTheActiveProfile_RecordedByIndexAndName_ChangesBoth()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();

        collection.GetByName("one")!.Name = "renamed";
        await store.SaveAsync(collection);

        var file = FileState();
        file.ActiveProfileIndex.Should().Be(1);
        file.ActiveProfileName.Should().Be("renamed");
    }

    /// <summary>The same for a rename made through an update of the one profile.</summary>
    [Fact]
    public async Task AnUpdateThatRenamesTheActiveProfile_KeepsItActive()
    {
        await SeedAsync();
        await RecordTheActiveProfileByNameOnlyAsync("one");
        using var store = new ProfileStore(_path);

        (await store.UpdateProfileAsync("one", p => p.Name = "renamed")).Should().BeTrue();

        var file = FileState();
        file.ActiveProfileIndex.Should().BeNull();
        file.ActiveProfile!.Name.Should().Be("renamed");
    }

    // ---- #1828: a change that fails leaves nothing unsaved in the cache ----------------------------------------------

    /// <summary>A save or an update canceled before it starts. The next load returns what the file holds.</summary>
    [Fact]
    public async Task ACanceledChange_DoesNotLeaveItsEditsInTheCache()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var canceled = new CancellationToken(canceled: true);

        var edited = await store.LoadAsync();
        edited.SetActiveByName("two");
        await FluentActions.Awaiting(() => store.SaveAsync(edited, canceled)).Should().ThrowAsync<OperationCanceledException>();
        var afterSave = store.Load();
        afterSave.Should().NotBeSameAs(edited);
        afterSave.ActiveProfile!.Name.Should().Be("one");
        (await store.LoadAsync()).Should().BeSameAs(afterSave, "an unchanged file is served from the cache");

        var loaded = afterSave.GetByName("one")!;
        loaded.HomeAccountId = "unsaved";
        await FluentActions.Awaiting(() => store.UpdateProfileAsync(loaded, p => p.HomeAccountId = "unsaved", canceled))
            .Should().ThrowAsync<OperationCanceledException>();
        (await store.LoadAsync()).GetByName("one")!.HomeAccountId.Should().BeNull();
    }

    /// <summary>
    /// A save that fails while writing. The file name leaves room for the lock file but not for the longer temporary file,
    /// so every system refuses to create it.
    /// </summary>
    [Fact]
    public async Task ASaveThatFailsWhileWriting_DoesNotLeaveItsEditsInTheCache()
    {
        await SeedAsync();
        var path = Path.Combine(_dir, new string('p', 245));
        File.Copy(_path, path);
        var before = await File.ReadAllBytesAsync(path);
        using var store = new ProfileStore(path);

        var first = await store.LoadAsync();
        first.SetActiveByName("two");
        await FluentActions.Awaiting(() => store.SaveAsync(first)).Should().ThrowAsync<IOException>();
        var second = await store.LoadAsync();
        second.Should().NotBeSameAs(first);
        second.ActiveProfile!.Name.Should().Be("one");

        second.SetActiveByName("two");
        FluentActions.Invoking(() => store.Save(second)).Should().Throw<IOException>();
        store.Load().ActiveProfile!.Name.Should().Be("one");

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty();
    }

    /// <summary>
    /// The caller tries again with the same collection after a failure. Its edits are still measured against what it
    /// loaded at first, so a change another process saved in between is kept.
    /// </summary>
    [Fact]
    public async Task ARetryAfterAFailedSave_StillMergesAgainstWhatTheCallerLoaded()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path) { LockTimeout = TimeSpan.FromMilliseconds(100) };
        var edited = await store.LoadAsync();
        edited.SetActiveByName("two");
        using (new FileStream(store.LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await FluentActions.Awaiting(() => store.SaveAsync(edited)).Should().ThrowAsync<ProfileStoreLockException>();
        store.Load().Should().NotBeSameAs(edited);

        using (var other = new ProfileStore(_path))
            await other.UpdateProfileAsync("one", p => p.Environment = EnvironmentInfo.Create(ProdUrl, "Prod"));

        await store.SaveAsync(edited);
        var file = FileState();
        file.ActiveProfile!.Name.Should().Be("two");
        file.GetByName("one")!.Environment!.Url.Should().Be(ProdUrl);
    }

    // ---- #1828: a profile the caller replaced takes nothing from the one before --------------------------------------

    /// <summary>
    /// The caller deletes <c>two</c> and creates another profile, which gets the same index, while another process
    /// chooses an environment for the old one. The new profile does not get it, even for the same user.
    /// </summary>
    [Theory]
    [InlineData("bob@fabrikam.com")]
    [InlineData("two@contoso.com")]
    public async Task AProfileTheCallerReplaced_DoesNotGetTheOldOnesEnvironment(string username)
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        var created = collection.GetByName("two")!.CreatedAt.AddMinutes(1);
        using (var other = new ProfileStore(_path))
            await other.UpdateProfileAsync("two", p => p.Environment = EnvironmentInfo.Create(ProdUrl, "Prod"));

        collection.RemoveByName("two");
        collection.Add(new AuthProfile { Name = "new", Username = username, CreatedAt = created });
        collection.GetByName("new")!.Index.Should().Be(2, "indexes are reused");
        await store.SaveAsync(collection);

        var file = FileState().GetByIndex(2)!;
        file.Name.Should().Be("new");
        file.Username.Should().Be(username);
        file.CreatedAt.Should().Be(created);
        file.Environment.Should().BeNull();
    }

    /// <summary>
    /// The same profile as a new object, with the account id filled in. It is not a replacement, so an environment
    /// another process chose meanwhile is kept.
    /// </summary>
    [Fact]
    public async Task ACopyOfTheSameProfile_StillGetsAnotherProcessesChange()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        using (var other = new ProfileStore(_path))
            await other.UpdateProfileAsync("two", p => p.Environment = EnvironmentInfo.Create(ProdUrl, "Prod"));

        var copy = collection.GetByName("two")!.Clone();
        copy.HomeAccountId = "oid-two.tid-two";
        collection.Profiles[collection.Profiles.FindIndex(p => p.Index == copy.Index)] = copy;
        await store.SaveAsync(collection);

        var two = FileState().GetByName("two")!;
        two.HomeAccountId.Should().Be("oid-two.tid-two");
        two.Environment!.Url.Should().Be(ProdUrl);
    }

    /// <summary>
    /// The caller replaces <c>two</c> while another process makes the old one active. Refused, as a delete of it would
    /// be, because the new profile would become active although nobody selected it.
    /// </summary>
    [Fact]
    public async Task AStaleReplacementOfTheProfileAnotherProcessMadeActive_IsRefused()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        var created = collection.GetByName("two")!.CreatedAt.AddMinutes(1);
        using (var other = new ProfileStore(_path))
        {
            var theirs = await other.LoadAsync();
            theirs.SetActiveByName("two");
            await other.SaveAsync(theirs);
        }

        var before = await File.ReadAllTextAsync(_path);
        collection.RemoveByName("two");
        collection.Add(new AuthProfile { Name = "new", CreatedAt = created });
        await FluentActions.Awaiting(() => store.SaveAsync(collection)).Should().ThrowAsync<ProfileConflictException>();
        (await File.ReadAllTextAsync(_path)).Should().Be(before, "nothing is written");
    }

    /// <summary>A new active profile under the old active one's index is recorded as active under its own name.</summary>
    [Fact]
    public async Task AReplacedActiveProfile_IsActiveUnderItsOwnName()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var collection = await store.LoadAsync();
        var created = collection.GetByName("one")!.CreatedAt.AddMinutes(1);

        collection.RemoveByName("one");
        collection.Add(new AuthProfile { Index = 1, Name = "new", CreatedAt = created }, setAsActive: true);
        await store.SaveAsync(collection);

        var file = FileState();
        file.ActiveProfileIndex.Should().Be(1);
        file.ActiveProfileName.Should().Be("new");
    }

    // ---- #1828: a late sign-in does not undo a newer account id ------------------------------------------------------

    /// <summary>
    /// The sign-in callback after another process changed the account id (or not). The sign-in has already put the new id
    /// on the caller's profile, so what counts is the id the caller had read. The last-used time is saved in every case.
    /// </summary>
    [Theory]
    [InlineData(null, null, "x", "x")]
    [InlineData("x", "x", "z", "z")]
    [InlineData("x", "y", "x", "y")]
    [InlineData("x", "y", "z", "y")]
    [InlineData("x", "y", "y", "y")]
    [InlineData(null, "y", "x", "y")]
    public async Task TheSignInCallback_OnlyReplacesTheAccountIdTheCallerHadRead(
        string? read, string? onDisk, string signedIn, string expected)
    {
        await SeedAsync();
        using var other = new ProfileStore(_path);
        await other.UpdateProfileAsync("one", p => p.HomeAccountId = read);
        using var store = new ProfileStore(_path);
        var loaded = (await store.LoadAsync()).GetByName("one")!;
        await other.UpdateProfileAsync("one", p => p.HomeAccountId = onDisk);

        loaded.HomeAccountId = signedIn;
        var usedAt = DateTimeOffset.UtcNow;
        (await store.UpdateProfileAsync(loaded, p =>
        {
            p.HomeAccountId = loaded.HomeAccountId;
            p.LastUsedAt = usedAt;
        })).Should().BeTrue();

        (await store.LoadAsync()).GetByName("one")!.HomeAccountId.Should().Be(expected);
        var one = FileState().GetByName("one")!;
        one.HomeAccountId.Should().Be(expected);
        one.LastUsedAt.Should().Be(usedAt);
    }

    /// <summary>A long-lived process signs in more than once on the profile object it holds. Each sign-in is saved.</summary>
    [Fact]
    public async Task RepeatedSignInsOnOneLoadedProfile_AreAllSaved()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        var loaded = (await store.LoadAsync()).GetByName("one")!;

        foreach (var id in new[] { "first", "second", "third" })
        {
            loaded.HomeAccountId = id;
            await store.UpdateProfileAsync(loaded, p => p.HomeAccountId = loaded.HomeAccountId);
            FileState().GetByName("one")!.HomeAccountId.Should().Be(id);
        }
    }

    /// <summary>
    /// A profile loaded from one store may be updated through another. A copy no store handed out says nothing about what
    /// was read, so the id in the file is kept.
    /// </summary>
    [Fact]
    public async Task TheAccountIdTheCallerHadRead_IsKnownAcrossStores_ButNotForACopy()
    {
        await SeedAsync();
        using var first = new ProfileStore(_path);
        using var second = new ProfileStore(_path);
        await first.UpdateProfileAsync("one", p => p.HomeAccountId = "x");
        var loaded = (await first.LoadAsync()).GetByName("one")!;

        await second.UpdateProfileAsync(loaded.Clone(), p => p.HomeAccountId = "copy");
        FileState().GetByName("one")!.HomeAccountId.Should().Be("x");

        await second.UpdateProfileAsync(loaded, p => p.HomeAccountId = "z");
        FileState().GetByName("one")!.HomeAccountId.Should().Be("z");
    }
}

/// <summary>Whether this system lets the test process create symbolic links (Windows may need a right for it).</summary>
internal static class ProfileLinkSupport
{
    /// <summary>Why the link tests are skipped, or null when they run.</summary>
    public static string? SkipReason { get; } = Probe();

    private static string? Probe()
    {
        var link = Path.Combine(Path.GetTempPath(), "ppds-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.CreateSymbolicLink(link, link + "-target");
            File.Delete(link);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "This system does not allow creating symbolic links. " + ex.Message;
        }
    }
}

/// <summary>A fact that needs symbolic links, reported as skipped where they cannot be created.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ProfileLinkFactAttribute : FactAttribute
{
    public ProfileLinkFactAttribute()
    {
        if (ProfileLinkSupport.SkipReason is { } reason)
            Skip = reason;
    }
}

/// <summary>A theory that needs symbolic links, reported as skipped where they cannot be created.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ProfileLinkTheoryAttribute : TheoryAttribute
{
    public ProfileLinkTheoryAttribute()
    {
        if (ProfileLinkSupport.SkipReason is { } reason)
            Skip = reason;
    }
}
