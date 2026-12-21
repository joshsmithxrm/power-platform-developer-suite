using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve;

public sealed class DaemonPoolLifecycleIntegrationTests
{
    private const string Url = "https://fixture.invalid:8443/OrgA";
    private static AuthProfile Profile(string principal, int index = 1) => new()
    {
        Index = index, Name = "dev", AuthMethod = AuthMethod.ClientSecret,
        ApplicationId = principal, TenantId = "fixture", CreatedAt = DateTimeOffset.UnixEpoch.AddDays(index),
        Environment = PPDS.Auth.Profiles.EnvironmentInfo.Create(Url, "Fixture")
    };
    private static ProfileCollection Store(params AuthProfile[] profiles) => new() { Profiles = profiles.ToList() };

    [Fact]
    public async Task CurrentRpcBinding_RenameKeepsIdentity_ReplacementRefusesOldIdentity()
    {
        var a = Profile("app-a");
        var data = Store(a);
        var builds = new List<string>();
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = sources =>
            {
                builds.Add(Assert.IsType<ProfileConnectionSourceAdapter>(Assert.Single(sources)).Source.Profile.ApplicationId!);
                return Mock.Of<IDataverseConnectionPool>();
            }
        };
        var first = await manager.GetOrCreateCurrentServiceProviderAsync(a, Url);
        data = Store(a.Clone());
        data.Profiles[0].Name = "renamed";
        data.Profiles[0].Index = 7;
        Assert.Same(first, await manager.GetOrCreateCurrentServiceProviderAsync(a, Url));
        var b = Profile("app-b");
        data = Store(b);
        var ex = await Assert.ThrowsAsync<RpcException>(() => manager.GetOrCreateCurrentServiceProviderAsync(a, Url));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, ex.StructuredErrorCode);
        Assert.NotSame(first, await manager.GetOrCreateCurrentServiceProviderAsync(b, Url));
        Assert.Equal(new[] { "app-a", "app-b" }, builds);
    }

    [Fact]
    public async Task WaitingForARetiredBuild_RefusesOldWaitersAndPreservesReplacement()
    {
        var a = Profile("app-a");
        var b = Profile("app-b");
        var data = Store(a);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bCount = 0;
        using var release = new ManualResetEventSlim();
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = sources =>
            {
                var source = Assert.IsType<ProfileConnectionSourceAdapter>(Assert.Single(sources)).Source;
                if (source.Profile.ApplicationId == "app-b")
                {
                    Interlocked.Increment(ref bCount);
                    return Mock.Of<IDataverseConnectionPool>();
                }
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("test build release");
                var pool = new Mock<IDataverseConnectionPool>();
                pool.Setup(p => p.DisposeAsync()).Returns(() => { retired.TrySetResult(); return ValueTask.CompletedTask; });
                return pool.Object;
            }
        };
        var old = manager.GetOrCreateCurrentServiceProviderAsync(a, Url);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            data = Store(b);
            var next = await manager.GetOrCreateCurrentServiceProviderAsync(b, Url);
            release.Set();
            await Assert.ThrowsAsync<RpcException>(() => old);
            await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(next, await manager.GetOrCreateCurrentServiceProviderAsync(b, Url));
            Assert.Equal(1, bCount);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ConcurrentSwitches_KeepTheTwoCapturedAccountsAndOrganizationPathsDistinct()
    {
        var a = Profile("app-a");
        var b = Profile("app-b", 2);
        b.Name = "other";
        var data = Store(a,b);
        var built = new ConcurrentDictionary<IDataverseConnectionPool,(string?,string)>();
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = sources =>
            {
                var source = Assert.IsType<ProfileConnectionSourceAdapter>(Assert.Single(sources)).Source;
                var pool = Mock.Of<IDataverseConnectionPool>();
                Assert.True(built.TryAdd(pool,(source.Profile.ApplicationId,source.EnvironmentUrl)));
                return pool;
            }
        };
        const string secondUrl = "https://fixture.invalid:8443/orga";
        var requests = Enumerable.Range(0,24).Select(async i =>
        {
            var selected = i % 2 == 0 ? a : b;
            var url = i % 3 == 0 ? secondUrl : Url;
            var provider = await manager.GetOrCreateCurrentServiceProviderAsync(selected,url);
            Assert.Equal((selected.ApplicationId,url),built[provider.GetRequiredService<IDataverseConnectionPool>()]);
        });
        await Task.WhenAll(requests);
        Assert.Equal(4,built.Count);
    }
}
