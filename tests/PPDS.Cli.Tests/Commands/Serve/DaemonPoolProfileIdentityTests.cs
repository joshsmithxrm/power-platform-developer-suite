using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Profile;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve;

/// <summary>
/// Issue #1723: the daemon must never serve a request on a pool built for an earlier profile that
/// had the same name or index. Only the pool is a fake (a real one would authenticate and connect);
/// profile resolution, the connection sources and the service provider are the production code, so
/// each fake records the profile its connection source was really built from.
/// </summary>
public sealed class DaemonPoolProfileIdentityTests
{
    private const string Url = "https://org.crm.dynamics.com";
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    private static AuthProfile Profile(int index, string? name, string objectId, DateTimeOffset createdAt) => new()
    {
        Index = index, Name = name, AuthMethod = AuthMethod.ClientSecret, Cloud = CloudEnvironment.Public,
        TenantId = "tenant", ApplicationId = "app-" + objectId, ObjectId = objectId, CreatedAt = createdAt,
        Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = Url, DisplayName = "Org" }
    };

    /// <summary>A pool built by the manager: which principal it is for, and whether it was disposed.</summary>
    private sealed record BuiltPool(string? ObjectId, IDataverseConnectionPool Pool, TaskCompletionSource Disposed);

    /// <summary>
    /// The manager under test. <see cref="Profiles"/> stands for the profile file: tests change it the
    /// way the CLI, TUI or a profiles/* call would, and the manager reads it on each request.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        public ProfileCollection Profiles { get; } = new();
        public List<BuiltPool> Built { get; } = new();
        public DaemonConnectionPoolManager Manager { get; }

        public Harness()
        {
            Manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(Profiles))
            {
                PoolFactory = sources =>
                {
                    var source = Assert.IsType<ProfileConnectionSourceAdapter>(Assert.Single(sources)).Source;
                    var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var pool = new Mock<IDataverseConnectionPool>();
                    pool.Setup(p => p.DisposeAsync()).Callback(() => disposed.TrySetResult()).Returns(ValueTask.CompletedTask);
                    pool.Setup(p => p.Dispose()).Callback(() => disposed.TrySetResult());
                    lock (Built) Built.Add(new BuiltPool(source.Profile.ObjectId, pool.Object, disposed));
                    return pool.Object;
                }
            };
        }

        public Task<IDataverseConnectionPool> RequestAsync(string nameOrIndex) =>
            Manager.GetOrCreatePoolAsync(new[] { nameOrIndex }, Url);

        public ValueTask DisposeAsync() => Manager.DisposeAsync();
    }

    [Fact]
    public async Task DeleteThenRecreateSameName_WithAnotherIdentity_NextRequestUsesNewIdentity_AndOldPoolIsDisposed()
    {
        await using var harness = new Harness();
        harness.Profiles.Add(Profile(1, "dev", "principal-a", Created));
        var first = await harness.RequestAsync("dev");

        // Another process (or profiles/delete then profiles/create) replaces "dev" with another principal.
        harness.Profiles.RemoveByName("dev");
        harness.Profiles.Add(Profile(2, "dev", "principal-b", Created.AddMinutes(5)));
        var next = await harness.RequestAsync("dev");

        Assert.NotSame(first, next);
        Assert.Equal(new[] { "principal-a", "principal-b" }, harness.Built.Select(b => b.ObjectId));
        Assert.Same(next, harness.Built[1].Pool);
        await HangBackstop.WaitAsync(harness.Built[0].Disposed.Task, "disposal of the deleted profile's pool");
        Assert.False(harness.Built[1].Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task UnnamedProfileIndexReused_ByAnotherIdentity_NextRequestUsesNewIdentity_AndOldPoolIsDisposed()
    {
        await using var harness = new Harness();
        harness.Profiles.Add(Profile(1, "keep", "principal-keep", Created));
        harness.Profiles.Add(Profile(2, null, "principal-a", Created.AddMinutes(1)));
        var first = await harness.RequestAsync("2");

        // Deleting [2] frees the index; the next profile created is given index 2 again.
        harness.Profiles.RemoveByIndex(2);
        var replacement = Profile(0, null, "principal-b", Created.AddMinutes(5));
        harness.Profiles.Add(replacement);
        Assert.Equal(2, replacement.Index);
        var next = await harness.RequestAsync("2");

        Assert.NotSame(first, next);
        Assert.Equal(new[] { "principal-a", "principal-b" }, harness.Built.Select(b => b.ObjectId));
        await HangBackstop.WaitAsync(harness.Built[0].Disposed.Task, "disposal of the index's earlier pool");
    }

    [Fact]
    public async Task RenameThenOldNameTakenByAnotherIdentity_EachNameIsServedByItsOwnIdentity()
    {
        await using var harness = new Harness();
        var original = Profile(1, "dev", "principal-a", Created);
        harness.Profiles.Add(original);
        var first = await harness.RequestAsync("dev");

        // Renamed by another process, which then creates a new "dev" for another principal.
        original.Name = "prod";
        harness.Profiles.Add(Profile(2, "dev", "principal-b", Created.AddMinutes(5)));

        var dev = await harness.RequestAsync("dev");
        var prod = await harness.RequestAsync("prod");

        Assert.Equal(new[] { "principal-a", "principal-b" }, harness.Built.Select(b => b.ObjectId));
        Assert.Same(harness.Built[1].Pool, dev);
        // The renamed profile is the same principal, so its pool is still the right one for it.
        Assert.Same(first, prod);
    }

    [Fact]
    public async Task RenameInvalidation_DisposesPoolFoundUnderOldName_AndNextRequestBuildsForCurrentProfile()
    {
        await using var harness = new Harness();
        var original = Profile(1, "dev", "principal-a", Created);
        harness.Profiles.Add(original);
        var first = await harness.RequestAsync("dev");

        original.Name = "prod";
        harness.Manager.InvalidateProfile("dev"); // what profiles/rename now does
        await HangBackstop.WaitAsync(harness.Built[0].Disposed.Task, "disposal of the pool found under the old name");

        var next = await harness.RequestAsync("prod");
        Assert.NotSame(first, next);
        Assert.Equal(new[] { "principal-a", "principal-a" }, harness.Built.Select(b => b.ObjectId));
    }

    [Fact]
    public async Task IdentityChangedInPlace_NextRequestRebuilds_AndOldPoolIsDisposed()
    {
        await using var harness = new Harness();
        var profile = Profile(1, "dev", "principal-a", Created);
        harness.Profiles.Add(profile);
        await harness.RequestAsync("dev");

        profile.ObjectId = "principal-b";
        await harness.RequestAsync("dev");

        Assert.Equal(new[] { "principal-a", "principal-b" }, harness.Built.Select(b => b.ObjectId));
        await HangBackstop.WaitAsync(harness.Built[0].Disposed.Task, "disposal of the earlier identity's pool");
    }

    [Fact]
    public async Task UnchangedProfile_ReusesOnePool_UnderNameAndIndex()
    {
        await using var harness = new Harness();
        harness.Profiles.Add(Profile(1, "dev", "principal-a", Created));
        var first = await harness.RequestAsync("dev");
        var again = await harness.RequestAsync("dev");
        var byIndex = await harness.RequestAsync("1");

        Assert.Same(first, again);
        Assert.Same(first, byIndex);
        Assert.Single(harness.Built);
        Assert.False(harness.Built[0].Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task InvalidateProfileByName_StillDisposesThatProfilesPools()
    {
        await using var harness = new Harness();
        harness.Profiles.Add(Profile(1, "dev", "principal-a", Created));
        harness.Profiles.Add(Profile(2, "other", "principal-other", Created.AddMinutes(1)));
        var dev = await harness.RequestAsync("dev");
        var other = await harness.RequestAsync("other");

        harness.Manager.InvalidateProfile("DEV");
        await HangBackstop.WaitAsync(harness.Built[0].Disposed.Task, "disposal of the invalidated profile's pool");

        Assert.False(harness.Built[1].Disposed.Task.IsCompleted);
        Assert.Same(other, await harness.RequestAsync("other"));
        Assert.NotSame(dev, await harness.RequestAsync("dev"));
        Assert.Equal(3, harness.Built.Count);
    }

    [Fact]
    public async Task ProfilesDelete_InvalidatesThePoolsOfTheDeletedProfile()
    {
        var pools = new Mock<IDaemonConnectionPoolManager>();
        var profiles = new Mock<IProfileService>();
        profiles.Setup(p => p.DeleteProfileAsync("dev", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using var services = new ServiceCollection().AddSingleton(profiles.Object).BuildServiceProvider();
        using var handler = new RpcMethodHandler(pools.Object, services);

        await handler.ProfilesDeleteAsync(name: "dev");

        pools.Verify(p => p.InvalidateProfile("dev"), Times.Once);
    }

    [Fact]
    public async Task ProfilesRename_InvalidatesThePoolsFoundUnderTheOldName()
    {
        var pools = new Mock<IDaemonConnectionPoolManager>();
        var profiles = new Mock<IProfileService>();
        profiles.Setup(p => p.UpdateProfileAsync("dev", "prod", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileSummary
            {
                Index = 3, Name = "prod", DisplayIdentifier = "[3] prod", AuthMethod = AuthMethod.ClientSecret,
                Cloud = "Public", Identity = "app"
            });
        await using var services = new ServiceCollection().AddSingleton(profiles.Object).BuildServiceProvider();
        using var handler = new RpcMethodHandler(pools.Object, services);

        await handler.ProfilesRenameAsync("dev", "prod");

        pools.Verify(p => p.InvalidateProfile("dev"), Times.Once);
        pools.Verify(p => p.InvalidateProfile("3"), Times.Once);
    }

    [Fact]
    public async Task ProfileFileChangedByAnotherProcess_NextRequestResolvesTheProfileAsItIsNow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ppds-1723-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "profiles.json");
            using (var writer = new ProfileStore(path))
            {
                var initial = new ProfileCollection();
                initial.Add(Profile(1, "dev", "principal-a", Created), setAsActive: true);
                await writer.SaveAsync(initial);
            }

            var executor = new Mock<IQueryExecutor>();
            executor.Setup(e => e.ExecuteFetchXmlAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new QueryResult { EntityLogicalName = "account", Columns = Array.Empty<QueryColumn>(), Records = Array.Empty<IReadOnlyDictionary<string, QueryValue>>(), Count = 0 });
            await using var queryServices = new ServiceCollection().AddSingleton(executor.Object).BuildServiceProvider();
            var pools = new Mock<IDaemonConnectionPoolManager>();
            var requestedUrls = new List<string>();
            pools.Setup(p => p.GetOrCreateCurrentServiceProviderAsync(It.IsAny<PPDS.Auth.Profiles.AuthProfile>(), It.IsAny<string>(), It.IsAny<Action<DeviceCodeInfo>?>(), It.IsAny<CancellationToken>()))
                .Callback((AuthProfile _, string url, Action<DeviceCodeInfo>? _, CancellationToken _) => requestedUrls.Add(url))
                .ReturnsAsync(queryServices);
            using var daemonStore = new ProfileStore(path);
            await using var authServices = new ServiceCollection()
                .AddSingleton(daemonStore)
                .AddSingleton(new Mock<IQueryHistoryService>().Object)
                .BuildServiceProvider();
            using var handler = new RpcMethodHandler(pools.Object, authServices);

            await handler.QueryFetchAsync(new QueryFetchRequest { FetchXml = "<fetch><entity name='account'/></fetch>", ProfileName = "dev" });

            // The CLI, in another process, deletes "dev" and re-creates it on another environment.
            using (var cli = new ProfileStore(path))
            {
                var changed = await cli.LoadAsync();
                changed.RemoveByName("dev");
                var recreated = Profile(2, "dev", "principal-b", Created.AddMinutes(5));
                recreated.Environment = new PPDS.Auth.Profiles.EnvironmentInfo { Url = "https://other.crm.dynamics.com", DisplayName = "Other" };
                changed.Add(recreated, setAsActive: true);
                await cli.SaveAsync(changed);
            }

            await handler.QueryFetchAsync(new QueryFetchRequest { FetchXml = "<fetch><entity name='account'/></fetch>", ProfileName = "dev" });

            Assert.Equal(new[] { Url, "https://other.crm.dynamics.com" }, requestedUrls);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
