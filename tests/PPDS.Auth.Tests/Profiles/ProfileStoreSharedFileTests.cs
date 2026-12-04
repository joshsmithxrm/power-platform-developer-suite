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
}
