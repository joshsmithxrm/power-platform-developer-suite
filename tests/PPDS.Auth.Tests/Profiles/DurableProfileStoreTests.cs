using System.Text.Json;
using System.Text.Json.Nodes;
using PPDS.Auth.Profiles;
using Xunit;

namespace PPDS.Auth.Tests.Profiles;

public sealed class DurableProfileStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ppds-records-").FullName;
    private string Source => Path.Combine(_directory, "profiles.json");
    private string Destination => Path.Combine(_directory, "records.json");
    private DurableProfileStore Store => new(Destination);
    private const string Rows = """
        [{"index":2,"name":"Build","authMethod":"deviceCode","createdAt":"2023-01-01T00:00:00Z",
          "environment":{"url":"https://test.invalid/Org","displayName":"Test"}},
         {"index":7,"authMethod":"deviceCode","createdAt":"2023-01-01T00:00:00Z"}]
        """;

    private void WriteLegacy(string selection = "", string rows = Rows) =>
        File.WriteAllText(Source, "{\"version\":2,\"profiles\":" + rows + selection + "}");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("", null)]
    [InlineData(",\"activeProfile\":\"build\"", 2)]
    [InlineData(",\"activeProfileIndex\":7", 7)]
    [InlineData(",\"activeProfile\":\"Build\",\"activeProfileIndex\":2", 2)]
    public async Task ImportPreservesMetadataSelectionAndOriginalBytes(string selection, int? selected)
    {
        WriteLegacy(selection);
        var original = File.ReadAllBytes(Source);
        Assert.True(await Store.ImportAsync(Source));
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.False(File.Exists(Source + ".lock"));
        var snapshot = await Store.LoadAsync();
        Assert.Equal(2, snapshot.Profiles.Count);
        var first = snapshot.Profiles.Single(p => p.Value.Index == 2);
        var other = snapshot.Profiles.Single(p => p.Value.Index == 7);
        Assert.NotEqual(first.Key, other.Key);
        Assert.NotEqual(Guid.Empty, first.Key);
        Assert.Equal("Build", first.Value.Name);
        Assert.Equal("https://test.invalid/Org", first.Value.Environment!.Url);
        Assert.Null(other.Value.Name);
        Assert.Null(other.Value.Environment);
        Assert.Equal(selected, snapshot.ActiveProfileId is Guid id ? snapshot.Profiles[id].Index : null);
        var saved = File.ReadAllBytes(Destination);
        File.Delete(Source);
        Assert.False(await Store.ImportAsync(Source));
        Assert.Equal(saved, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task RenameReorderAndCachedAccountMetadataRetainIdsAndMergeByRecord()
    {
        const string obj = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string tenant = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        const string home = obj + "." + tenant;
        var rows = Rows.Replace("\"name\":\"Build\"", $"\"name\":\"Build\",\"tenantId\":\"{tenant}\",\"objectId\":\"{obj}\"");
        WriteLegacy(",\"activeProfileIndex\":2", rows);
        await Store.ImportAsync(Source);
        var first = await Store.LoadAsync();
        var otherWriter = await Store.LoadAsync();
        var id = first.ActiveProfileId!.Value;
        var second = first.Profiles.Keys.Single(k => k != id);
        otherWriter.Profiles[id].Index = 7;
        otherWriter.Profiles[second].Index = 2;
        otherWriter.ActiveProfileId = second;
        await Store.SaveAsync(otherWriter);
        first.Profiles[id].Name = "Renamed";
        first.Profiles[id].Environment!.Url = "https://new.invalid/Org";
        await Store.SaveAsync(first);
        var reauth = await Store.LoadAsync();
        var staleDefault = await Store.LoadAsync();
        reauth.Profiles[id].HomeAccountId = home;
        reauth.Profiles[id].LastUsedAt = DateTimeOffset.UnixEpoch;
        await Store.SaveAsync(reauth);
        staleDefault.Profiles[id].Environment!.Url = "https://updated.invalid/Org";
        await Store.SaveAsync(staleDefault);

        var saved = await Store.LoadAsync();
        Assert.Equal(second, saved.ActiveProfileId);
        Assert.Equal(7, saved.Profiles[id].Index);
        Assert.Equal(2, saved.Profiles[second].Index);
        Assert.Equal("Renamed", saved.Profiles[id].Name);
        Assert.Equal("https://updated.invalid/Org", saved.Profiles[id].Environment!.Url);
        Assert.Equal(home, saved.Profiles[id].HomeAccountId);
    }

    [Fact]
    public async Task IdenticalReplacementInOneSaveCannotBeChangedByOldSnapshots()
    {
        WriteLegacy(",\"activeProfileIndex\":2");
        await Store.ImportAsync(Source);
        var staleUpdate = await Store.LoadAsync();
        var staleDelete = await Store.LoadAsync();
        var replace = await Store.LoadAsync();
        var id = replace.ActiveProfileId!.Value;
        var metadata = replace.Profiles[id].Clone();
        replace.Remove(id);
        var replacementId = replace.Add(metadata);
        Assert.NotEqual(id, replacementId);
        replace.ActiveProfileId = replacementId;
        await Store.SaveAsync(replace);
        var replacementBytes = File.ReadAllBytes(Destination);

        staleUpdate.Profiles[id].Name = "stale update";
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(staleUpdate));
        Assert.Equal(replacementBytes, File.ReadAllBytes(Destination));
        Assert.True(staleDelete.Remove(id));
        await Store.SaveAsync(staleDelete);
        var saved = await Store.LoadAsync();
        Assert.False(saved.Profiles.ContainsKey(id));
        Assert.Equal(replacementId, saved.ActiveProfileId);
        Assert.Equal("Build", saved.Profiles[replacementId].Name);
    }

    [Fact]
    public async Task CompletedImportRetryDoesNotConsultALockedLegacyStore()
    {
        WriteLegacy();
        Assert.True(await Store.ImportAsync(Source));
        var saved = File.ReadAllBytes(Destination);
        using var writer = new FileStream(Source + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.False(await Store.ImportAsync(Source, deadline.Token));
        Assert.Equal(saved, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task RemovingAllProfilesKeepsTheImportReceiptAndRetryDoesNotResurrectThem()
    {
        WriteLegacy(",\"activeProfile\":\"Build\"");
        await Store.ImportAsync(Source);
        var snapshot = await Store.LoadAsync();
        foreach (var id in snapshot.Profiles.Keys.ToArray()) snapshot.Remove(id);
        await Store.SaveAsync(snapshot);
        var empty = File.ReadAllBytes(Destination);
        Assert.False(await Store.ImportAsync(Source));
        Assert.Equal(empty, File.ReadAllBytes(Destination));
        Assert.Empty((await Store.LoadAsync()).Profiles);
    }

    [Theory]
    [InlineData("""{"version":1,"activeIndex":1,"profiles":{"1":{"name":"old"}}}""")]
    [InlineData("""{"version":4,"profiles":[]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"authMethod":"deviceCode","unexpected":"metadata"}]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"authMethod":"clientSecret"}]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1}]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"authMethod":"deviceCode"},{"index":1,"authMethod":"deviceCode"}]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"name":"A","authMethod":"deviceCode"},{"index":2,"name":"a","authMethod":"deviceCode"}]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"authMethod":"deviceCode","environment":{"url":"relative"}}]}""")]
    [InlineData("""{"version":2,"profiles":[],"activeProfile":"lost"}""")]
    [InlineData("""{"version":2,"profiles":[],"activeProfileIndex":42}""")]
    [InlineData("""{"version":2,"profiles":[],"profiles":[]}""")]
    [InlineData("""{"version":2,"profiles":""")]
    public async Task InvalidSourceIsPreservedAndDestinationStaysAbsent(string input)
    {
        File.WriteAllText(Source, input);
        var bytes = File.ReadAllBytes(Source);
        var failure = await Record.ExceptionAsync(() => Store.ImportAsync(Source));
        Assert.True(failure is InvalidDataException or InvalidOperationException or JsonException);
        Assert.Equal(bytes, File.ReadAllBytes(Source));
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task ContradictoryActiveFieldsAreRejected()
    {
        WriteLegacy(",\"activeProfileIndex\":7,\"activeProfile\":\"Build\"");
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.ImportAsync(Source));
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task IndependentAndUnreadableDestinationsAreNeverOverwritten()
    {
        WriteLegacy();
        Assert.Throws<ArgumentException>(() => new DurableProfileStore(Source));
        await Store.InitializeAsync();
        var original = File.ReadAllBytes(Destination);
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.ImportAsync(Source));
        await Assert.ThrowsAnyAsync<IOException>(() => Store.InitializeAsync());
        Assert.Equal(original, File.ReadAllBytes(Destination));
        File.WriteAllText(Destination, "{");
        await Assert.ThrowsAnyAsync<JsonException>(() => Store.ImportAsync(Source));
        Assert.Equal("{", File.ReadAllText(Destination));
    }

    [Theory]
    [InlineData("drift")]
    [InlineData("cancel")]
    [InlineData("io")]
    [InlineData("appeared")]
    public async Task FailureAfterStagingPreservesSourceAndAnyExistingDestination(string failure)
    {
        WriteLegacy();
        var store = Store;
        using var cts = new CancellationTokenSource();
        store.BeforeImportPublicationAsync = () =>
        {
            if (failure == "drift") WriteLegacy(",\"activeProfileIndex\":7");
            if (failure == "cancel") cts.Cancel();
            if (failure == "io") throw new IOException("simulated interruption");
            if (failure == "appeared") File.WriteAllText(Destination, "external file");
            return Task.CompletedTask;
        };
        var error = await Record.ExceptionAsync(() => store.ImportAsync(Source, cts.Token));
        switch (failure)
        {
            case "drift": Assert.IsType<ProfileConflictException>(error); break;
            case "cancel": Assert.IsAssignableFrom<OperationCanceledException>(error); break;
            default: Assert.IsAssignableFrom<IOException>(error); break;
        }
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        if (failure == "appeared") Assert.Equal("external file", File.ReadAllText(Destination));
        else
        {
            Assert.False(File.Exists(Destination));
            Assert.True(await Store.ImportAsync(Source));
            Assert.False(await Store.ImportAsync(Source));
            Assert.Equal(2, (await Store.LoadAsync()).Profiles.Count);
        }
    }

    [Fact]
    public async Task ExistingLegacyLockIsHeldThroughStagingWithoutChangingItsContents()
    {
        WriteLegacy();
        var original = File.ReadAllBytes(Source);
        File.WriteAllText(Source + ".lock", "unchanged");
        var store = Store;
        store.BeforeImportPublicationAsync = () =>
        {
            Assert.ThrowsAny<IOException>(() =>
            {
                using var writer = new FileStream(Source + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            return Task.CompletedTask;
        };
        Assert.True(await store.ImportAsync(Source));
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.Equal("unchanged", File.ReadAllText(Source + ".lock"));
        using var released = new FileStream(Source + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task ConcurrentImportersElectOnePublisherAndReturnTheSameIds()
    {
        WriteLegacy();
        var first = Store;
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.BeforeImportPublicationAsync = () => { staged.SetResult(); return release.Task; };
        var one = first.ImportAsync(Source);
        await staged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var two = Store.ImportAsync(Source);
        release.SetResult();
        Assert.Equal(new[] { true, false }, await Task.WhenAll(one, two));
        var ids = (await Store.LoadAsync()).Profiles.Keys.ToArray();
        Assert.False(await Store.ImportAsync(Source));
        Assert.Equal(ids, (await Store.LoadAsync()).Profiles.Keys.ToArray());
    }

    [Fact]
    public async Task ConflictingActiveSelectionsPreservePublishedData()
    {
        WriteLegacy();
        await Store.ImportAsync(Source);
        var a = await Store.LoadAsync();
        var b = await Store.LoadAsync();
        var ids = a.Profiles.Keys.ToArray();
        a.ActiveProfileId = ids[0];
        b.ActiveProfileId = ids[1];
        await Store.SaveAsync(a);
        var published = File.ReadAllBytes(Destination);
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(b));
        Assert.Equal(published, File.ReadAllBytes(Destination));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.SaveAsync(a));
    }

    [Fact]
    public async Task ConcurrentCreatesUsingTheSameIndexAreRefusedWithoutReplacingTheFirst()
    {
        await Store.InitializeAsync();
        var a = await Store.LoadAsync();
        var b = await Store.LoadAsync();
        var id = a.Add(new AuthProfile { AuthMethod = AuthMethod.DeviceCode, Name = "one" });
        b.Add(new AuthProfile { AuthMethod = AuthMethod.DeviceCode, Name = "two" });
        await Store.SaveAsync(a);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.SaveAsync(b));
        var retry = await Store.LoadAsync();
        var other = retry.Add(new AuthProfile { AuthMethod = AuthMethod.DeviceCode, Name = "two" });
        await Store.SaveAsync(retry);
        var result = await Store.LoadAsync();
        Assert.Equal(1, result.Profiles[id].Index);
        Assert.Equal(2, result.Profiles[other].Index);
    }

    [Fact]
    public async Task KnownIdentityChangesRequireAnExplicitNewRecord()
    {
        await Store.InitializeAsync();
        var add = await Store.LoadAsync();
        var id = add.Add(new AuthProfile { AuthMethod = AuthMethod.DeviceCode, ObjectId = "existing" });
        await Store.SaveAsync(add);
        var before = File.ReadAllBytes(Destination);
        var edit = await Store.LoadAsync();
        edit.Profiles[id].ObjectId = "different";
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(edit));
        Assert.Equal(before, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task ImportAcceptsLegacyUtf16AndKeepsMissingCreationTimeStable()
    {
        const string json = """{"profiles":[{"index":1,"authMethod":"deviceCode"}],"activeProfileIndex":1}""";
        File.WriteAllText(Source, json, System.Text.Encoding.Unicode);
        var original = File.ReadAllBytes(Source);
        Assert.True(await Store.ImportAsync(Source));
        var snapshot = await Store.LoadAsync();
        Assert.Equal(DateTimeOffset.UnixEpoch, snapshot.Profiles[snapshot.ActiveProfileId!.Value].CreatedAt);
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task UndecodableSourceIsPreserved()
    {
        byte[] original = [0xff, 0xfe, 0x7b];
        File.WriteAllBytes(Source, original);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.ImportAsync(Source));
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task SnapshotCannotWriteAnIndependentStoreOrItsFileCopy()
    {
        await Store.InitializeAsync();
        var mine = await Store.LoadAsync();
        var metadata = new AuthProfile { AuthMethod = AuthMethod.DeviceCode, Name = "new" };
        var first = mine.Add(metadata);
        metadata.Name = "changed outside";
        Assert.Equal("new", mine.Profiles[first].Name);
        Assert.Equal(1, mine.Profiles[first].Index);
        var other = new DurableProfileStore(Path.Combine(_directory, "other.json"));
        await other.InitializeAsync();
        await Assert.ThrowsAsync<ProfileConflictException>(() => other.SaveAsync(mine));
        File.Copy(Destination, Path.Combine(_directory, "copy.json"));
        var copy = new DurableProfileStore(Path.Combine(_directory, "copy.json"));
        await Assert.ThrowsAsync<ProfileConflictException>(() => copy.SaveAsync(mine));
        await Store.SaveAsync(mine);
        Assert.Equal(first, (await Store.LoadAsync()).Profiles.Single().Key);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("missing-receipt")]
    [InlineData("unknown-field")]
    [InlineData("unknown-version")]
    [InlineData("missing-creation")]
    public async Task RejectsInvalidInitializedStoreWithoutRepairingIt(string mutation)
    {
        WriteLegacy();
        await Store.ImportAsync(Source);
        var text = File.ReadAllText(Destination);
        var document = JsonNode.Parse(text)!.AsObject();
        var records = document["profiles"]!.AsObject();
        var ids = records.Select(p => p.Key).ToArray();
        switch (mutation)
        {
            case "zero": text = text.Replace(ids[0], Guid.Empty.ToString()); break;
            case "missing": text = text.Replace(ids[0], ""); break;
            case "duplicate": text = text.Replace(ids[1], ids[0]); break;
            case "missing-receipt": document.Remove("imported"); text = document.ToJsonString(); break;
            case "unknown-field": document["extra"] = 2; text = document.ToJsonString(); break;
            case "unknown-version": document["version"] = 12; text = document.ToJsonString(); break;
            case "missing-creation": records[ids[0]]!.AsObject().Remove("createdAt"); text = document.ToJsonString(); break;
        }
        File.WriteAllText(Destination, text);
        var failure = await Record.ExceptionAsync(() => Store.ImportAsync(Source));
        Assert.True(failure is InvalidDataException or JsonException);
        Assert.Equal(text, File.ReadAllText(Destination));
    }

    [Theory]
    [InlineData("applicationId", "unchanged")]
    [InlineData("applicationId", "case")]
    [InlineData("applicationId", "trim")]
    [InlineData("applicationId", "pad")]
    [InlineData("tenantId", "case")]
    [InlineData("tenantId", "trim")]
    [InlineData("tenantId", "pad")]
    [InlineData("objectId", "case")]
    [InlineData("objectId", "trim")]
    [InlineData("objectId", "pad")]
    public async Task StaleGuidEditPreservesConcurrentNameAndDefault(string field, string edit)
    {
        const string guid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var original = edit == "trim" ? $" {guid} " : guid;
        var row = new JsonObject
        {
            ["index"] = 1,
            ["name"] = "Original",
            ["authMethod"] = field == "applicationId" ? "managedIdentity" : "deviceCode",
            ["environment"] = new JsonObject { ["url"] = "https://initial.invalid/" },
            [field] = original
        };
        WriteLegacy(",\"activeProfileIndex\":1", new JsonArray(row).ToJsonString());
        await Store.ImportAsync(Source);
        var first = await Store.LoadAsync();
        var stale = await Store.LoadAsync();
        var id = first.ActiveProfileId!.Value;
        first.Profiles[id].Name = "New name";
        first.Profiles[id].Environment!.Url = "https://new.invalid/";
        await Store.SaveAsync(first);
        var committed = File.ReadAllBytes(Destination);

        var requested = edit switch { "case" => guid.ToUpperInvariant(), "pad" => $" {guid} ", _ => guid };
        var profile = stale.Profiles[id];
        profile.LastUsedAt = DateTimeOffset.UnixEpoch;
        switch (field)
        {
            case "applicationId": profile.ApplicationId = requested; break;
            case "tenantId": profile.TenantId = requested; break;
            case "objectId": profile.ObjectId = requested; break;
        }

        var refused = edit is "trim" or "pad";
        if (refused)
        {
            await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(stale));
            Assert.Equal(committed, File.ReadAllBytes(Destination));
        }
        else
        {
            await Store.SaveAsync(stale);
        }
        var saved = await Store.LoadAsync();
        Assert.Equal(id, saved.ActiveProfileId);
        Assert.Equal("New name", saved.Profiles[id].Name);
        Assert.Equal("https://new.invalid/", saved.Profiles[id].Environment!.Url);
        Assert.Equal(refused ? (DateTimeOffset?)null : DateTimeOffset.UnixEpoch, saved.Profiles[id].LastUsedAt);
        var value = field switch
        {
            "applicationId" => saved.Profiles[id].ApplicationId,
            "tenantId" => saved.Profiles[id].TenantId,
            _ => saved.Profiles[id].ObjectId
        };
        Assert.Equal(refused ? original : requested, value);
    }

    [Theory]
    [InlineData(null, "app-a")]
    [InlineData("app-a", null)]
    [InlineData("app-a", "app-b")]
    public async Task ChangingManagedIdentitySelectorRequiresAnotherRecord(string? original, string? requested)
    {
        await Store.InitializeAsync();
        var create = await Store.LoadAsync();
        var id = create.Add(new AuthProfile { AuthMethod = AuthMethod.ManagedIdentity, ApplicationId = original });
        await Store.SaveAsync(create);
        var edit = await Store.LoadAsync();
        var committed = File.ReadAllBytes(Destination);
        edit.Profiles[id].ApplicationId = requested;
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(edit));
        Assert.Equal(committed, File.ReadAllBytes(Destination));
        Assert.Equal(original, (await Store.LoadAsync()).Profiles[id].ApplicationId);
    }

    [Theory]
    [InlineData("select", null, "app-a")]
    [InlineData("select", "app-a", null)]
    [InlineData("default", null, "app-a")]
    [InlineData("default", "app-a", null)]
    [InlineData("select-and-default", null, "app-a")]
    [InlineData("rename", "app-a", "app-b")]
    [InlineData("delete", "app-a", null)]
    public async Task StaleSnapshotCannotSelectOrEditAReboundRecord(string change, string? oldClient, string? currentClient)
    {
        await Store.InitializeAsync();
        var create = await Store.LoadAsync();
        var id = create.Add(new AuthProfile { AuthMethod = AuthMethod.ManagedIdentity, ApplicationId = oldClient });
        await Store.SaveAsync(create);
        var stale = await Store.LoadAsync();

        // Model a file already written by the earlier store implementation, preserving its original key.
        var disk = JsonNode.Parse(File.ReadAllText(Destination))!;
        var row = disk["profiles"]![id.ToString()]!.AsObject();
        if (currentClient == null) row.Remove("applicationId");
        else row["applicationId"] = currentClient;
        File.WriteAllText(Destination, disk.ToJsonString());
        var committed = File.ReadAllBytes(Destination);

        if (change is "select" or "select-and-default") stale.ActiveProfileId = id;
        if (change is "default" or "select-and-default")
            stale.Profiles[id].Environment = new EnvironmentInfo { Url = "https://stale.invalid/Org" };
        if (change == "rename") stale.Profiles[id].Name = "renamed";
        if (change == "delete") stale.Remove(id);
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(stale));
        Assert.Equal(committed, File.ReadAllBytes(Destination));
    }

    [Theory]
    [InlineData("objectId", "alpha", null)]
    [InlineData("objectId", null, "beta")]
    [InlineData("tenantId", "tenant", null)]
    [InlineData("homeAccountId", null, "unknown.home")]
    [InlineData("homeAccountId", "known.home", null)]
    [InlineData("puid", "account", null)]
    public async Task OrdinaryEditsCannotClearOrAssumePrincipalEvidence(string field, string? initial, string? edit)
    {
        var row = new JsonObject { ["index"] = 1, ["authMethod"] = "deviceCode", [field] = initial };
        WriteLegacy(rows: new JsonArray(row).ToJsonString());
        await Store.ImportAsync(Source);
        var snapshot = await Store.LoadAsync();
        var profile = snapshot.Profiles.Single().Value;
        switch (field)
        {
            case "objectId": profile.ObjectId = edit; break;
            case "tenantId": profile.TenantId = edit; break;
            case "homeAccountId": profile.HomeAccountId = edit; break;
            case "puid": profile.Puid = edit; break;
        }
        var committed = File.ReadAllBytes(Destination);
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(snapshot));
        Assert.Equal(committed, File.ReadAllBytes(Destination));
    }

    [Theory]
    [InlineData(" ", null)]
    [InlineData("\t", null)]
    [InlineData("", null)]
    [InlineData(" ", 1)]
    public async Task BlankLegacyNameHintIsAbsentAndStoredNameIsPreserved(string name, int? activeIndex)
    {
        var row = new JsonObject { ["index"] = 1, ["name"] = name, ["authMethod"] = "deviceCode" };
        var doc = new JsonObject { ["version"] = 2, ["activeProfile"] = name, ["profiles"] = new JsonArray(row) };
        if (activeIndex.HasValue) doc["activeProfileIndex"] = activeIndex.Value;
        File.WriteAllText(Source, doc.ToJsonString());
        var original = File.ReadAllBytes(Source);
        using var legacy = new ProfileStore(Source);
        var expected = (await legacy.LoadAsync()).ActiveProfile?.Index;
        Assert.Equal(activeIndex, expected);
        Assert.True(await Store.ImportAsync(Source));
        var imported = await Store.LoadAsync();
        var entry = Assert.Single(imported.Profiles);
        Assert.Equal(name, entry.Value.Name);
        Assert.Equal(expected.HasValue ? entry.Key : (Guid?)null, imported.ActiveProfileId);
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Theory]
    [InlineData("cccccccc-cccc-cccc-cccc-cccccccccccc.bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")]
    [InlineData("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.cccccccc-cccc-cccc-cccc-cccccccccccc")]
    public async Task DifferentHomeAccountRequiresIndependentVerification(string returnedHome)
    {
        await Store.InitializeAsync();
        var create = await Store.LoadAsync();
        var id = create.Add(new AuthProfile
        {
            AuthMethod = AuthMethod.DeviceCode,
            ObjectId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            TenantId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
        });
        await Store.SaveAsync(create);
        var update = await Store.LoadAsync();
        update.Profiles[id].HomeAccountId = returnedHome;
        var committed = File.ReadAllBytes(Destination);
        await Assert.ThrowsAsync<ProfileConflictException>(() => Store.SaveAsync(update));
        Assert.Equal(committed, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task StaleLegacyNameAlongsideValidIndexCannotBeImported()
    {
        // Indexed 1.x rename left the old active name beside a valid index.
        WriteLegacy(",\"activeProfile\":\"Previous\",\"activeProfileIndex\":2");
        var original = File.ReadAllBytes(Source);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.ImportAsync(Source));
        Assert.False(File.Exists(Destination));
        Assert.Equal(original, File.ReadAllBytes(Source));
    }

    [Fact]
    public async Task TwoDefaultsForTheSameUnchangedBindingKeepTheLastSuccessfulSave()
    {
        WriteLegacy(",\"activeProfileIndex\":2");
        await Store.ImportAsync(Source);
        var first = await Store.LoadAsync();
        var second = await Store.LoadAsync();
        var id = first.ActiveProfileId!.Value;
        first.Profiles[id].Environment!.Url = "https://first.invalid/Org";
        second.Profiles[id].Environment!.Url = "https://second.invalid/Org";
        await Store.SaveAsync(first);
        await Store.SaveAsync(second);
        Assert.Equal("https://second.invalid/Org", (await Store.LoadAsync()).Profiles[id].Environment!.Url);
    }
}
