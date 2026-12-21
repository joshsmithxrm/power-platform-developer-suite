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

    private static AuthProfile User(string id)
    {
        var p = Profile(id);
        p.AuthMethod = AuthMethod.DeviceCode;
        p.ObjectId = id;
        return p;
    }

    [Fact]
    [Trait("AC", "AC-DAEMON-IDENTITY-01")]
    public async Task RecordingAccount_KeepsWaitingRequestsOnOneBuild()
    {
        var user = User("principal");
        var data = Store(user);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int builds = 0;
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = _ =>
            {
                Interlocked.Increment(ref builds);
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("test build release");
                return Mock.Of<IDataverseConnectionPool>();
            }
        };
        var first = manager.GetOrCreatePoolAsync(["dev"], Url);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var waiting = manager.GetOrCreatePoolAsync(["dev"], Url);
            user.HomeAccountId = "principal.tenant";
            var next = manager.GetOrCreatePoolAsync(["dev"], Url);
            release.Set();
            var pools = await Task.WhenAll(first, waiting, next);
            Assert.All(pools, pool => Assert.Same(pools[0], pool));
            Assert.Equal(1, builds);
        }
        finally { release.Set(); }
    }

    [Fact]
    [Trait("AC", "AC-DAEMON-IDENTITY-01")]
    public async Task RecordingAccount_KeepsInFlightPoolAndReusesIt()
    {
        var user = User("principal");
        user.AuthMethod = AuthMethod.InteractiveBrowser;
        var data = Store(user);
        var operation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = _ =>
            {
                var pool = new Mock<IDataverseConnectionPool>();
                pool.Setup(p => p.EnsureInitializedAsync(default)).Returns(operation.Task);
                pool.Setup(p => p.DisposeAsync()).Returns(() =>
                {
                    operation.TrySetCanceled();
                    return ValueTask.CompletedTask;
                });
                return pool.Object;
            }
        };
        var first = await manager.GetOrCreatePoolAsync(["dev"], Url);
        var pending = first.EnsureInitializedAsync();
        user.HomeAccountId = "principal.tenant";
        Assert.Same(first, await manager.GetOrCreatePoolAsync(["dev"], Url));
        operation.SetResult();
        await pending;
    }

    [Theory]
    [InlineData("changed account")]
    [InlineData("cleared account")]
    [InlineData("different principal")]
    [InlineData("recreated")]
    [InlineData("certificate path")]
    [InlineData("certificate thumbprint")]
    [InlineData("certificate store")]
    [InlineData("certificate location")]
    [Trait("AC", "AC-DAEMON-IDENTITY-01")]
    public async Task RecordingAccount_AcceptsEarlierSnapshot_UntilIdentityChanges(string change)
    {
        var user = User("principal");
        user.CertificatePath = "fixture.pfx";
        user.CertificateThumbprint = "aabb";
        user.CertificateStoreName = "My";
        user.CertificateStoreLocation = "CurrentUser";
        var earlier = user.Clone();
        var data = Store(user);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.DisposeAsync()).Returns(() => { retired.TrySetResult(); return ValueTask.CompletedTask; });
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = _ => pool.Object
        };
        var first = await manager.GetOrCreateCurrentServiceProviderAsync(earlier, Url);
        user.HomeAccountId = "PRINCIPAL.tenant";
        Assert.Same(first, await manager.GetOrCreateCurrentServiceProviderAsync(earlier, Url));
        Assert.Same(first, await manager.GetOrCreateCurrentServiceProviderAsync(user, Url));
        var recorded = user.Clone();
        switch (change)
        {
            case "changed account": user.HomeAccountId = "principal.other"; break;
            case "cleared account": user.HomeAccountId = null; break;
            case "different principal": user.ObjectId = "other"; break;
            case "recreated": data = Store(user.Clone()); data.Profiles[0].CreatedAt = user.CreatedAt.AddMinutes(1); break;
            case "certificate path": user.CertificatePath = "Fixture.pfx"; break;
            case "certificate thumbprint": user.CertificateThumbprint = "AABB"; break;
            case "certificate store": user.CertificateStoreName = "MY"; break;
            case "certificate location": user.CertificateStoreLocation = "currentuser"; break;
        }
        var ex = await Assert.ThrowsAsync<RpcException>(() => manager.GetOrCreateCurrentServiceProviderAsync(recorded, Url));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, ex.StructuredErrorCode);
        await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (change.StartsWith("certificate", StringComparison.Ordinal))
        {
            var stale = await Assert.ThrowsAsync<RpcException>(() => manager.GetOrCreateCurrentServiceProviderAsync(earlier, Url));
            Assert.Equal(ErrorCodes.Auth.ProfileNotFound, stale.StructuredErrorCode);
        }
    }

    [Theory]
    [InlineData(null, "principal.tenant")]
    [InlineData("second", "secondish.tenant")]
    [InlineData("second", "guest.tenant")]
    [Trait("AC", "AC-DAEMON-IDENTITY-01")]
    public async Task MultiProfilePool_RequiresEvidenceForEachRecordedAccount(string? objectId, string account)
    {
        var first = User("first");
        var second = User("second");
        second.Name = "other";
        second.Index = 2;
        second.ObjectId = objectId;
        var snapshot = second.Clone();
        var data = Store(first, second);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = sources =>
            {
                Assert.Equal(2, sources.Length);
                var pool = new Mock<IDataverseConnectionPool>();
                pool.Setup(p => p.DisposeAsync()).Returns(() => { retired.TrySetResult(); return ValueTask.CompletedTask; });
                return pool.Object;
            }
        };
        var original = await manager.GetOrCreatePoolAsync(["dev", "other"], Url);
        first.HomeAccountId = "first.tenant";
        Assert.Same(original, await manager.GetOrCreatePoolAsync(["other", "dev"], Url));
        second.HomeAccountId = account;
        var ex = await Assert.ThrowsAsync<RpcException>(() => manager.GetOrCreateCurrentServiceProviderAsync(snapshot, Url));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, ex.StructuredErrorCode);
        await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotSame(original, await manager.GetOrCreatePoolAsync(["dev", "other"], Url));
    }

    [Fact]
    public async Task MalformedInvalidation_LeavesExistingPoolAvailable()
    {
        var data = Store(User("principal"));
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = _ => Mock.Of<IDataverseConnectionPool>()
        };
        var first = await manager.GetOrCreatePoolAsync(["dev"], Url);
        manager.InvalidateEnvironment("invalid");
        Assert.Same(first, await manager.GetOrCreatePoolAsync(["dev"], Url));
    }

    [Fact]
    public async Task MalformedConnectionUrl_IdentifiesConnectionInput()
    {
        var data = Store(User("principal"));
        await using var manager = new DaemonConnectionPoolManager(loadProfilesAsync: _ => Task.FromResult(data))
        {
            PoolFactory = _ => Mock.Of<IDataverseConnectionPool>()
        };
        var ex = await Assert.ThrowsAsync<PpdsException>(() => manager.GetOrCreatePoolAsync(["dev"], "invalid"));
        Assert.Contains("connection", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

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
