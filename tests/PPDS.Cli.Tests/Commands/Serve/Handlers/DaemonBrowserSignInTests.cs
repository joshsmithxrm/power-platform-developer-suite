using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nerdbank.Streams;
using PPDS.Auth.Credentials;
using PPDS.Auth.DependencyInjection;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using StreamJsonRpc;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary><see cref="BrowserSignIn.Opening"/> is process-wide, and every daemon takes it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DaemonBrowserSignInCollection
{
    public const string Name = "Daemon browser sign-in (process-wide hook)";
}

[Collection(DaemonBrowserSignInCollection.Name)]
[Trait("Category", "Unit")]
public class DaemonBrowserSignInTests
{
    [Fact]
    public async Task TheClientIsToldAboutABrowserSignIn_AndCanStopIt()
    {
        var limit = TimeSpan.FromSeconds(30);
        await using var auth = new ServiceCollection().AddAuthServices().BuildServiceProvider();
        using var daemon = new RpcMethodHandler(Mock.Of<IDaemonConnectionPoolManager>(), auth);
        var (daemonStream, clientStream) = FullDuplexStream.CreatePair();
        using var daemonRpc = new JsonRpc(new HeaderDelimitedMessageHandler(daemonStream, new SystemTextJsonFormatter()));
        using var clientRpc = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, new SystemTextJsonFormatter()));
        var started = new TaskCompletionSource<JsonElement>();
        var ended = new TaskCompletionSource<JsonElement>();
        clientRpc.AddLocalRpcMethod("auth/browserSignIn", (JsonElement notice) => { started.TrySetResult(notice); });
        clientRpc.AddLocalRpcMethod("auth/browserSignInEnded", (JsonElement notice) => { ended.TrySetResult(notice); });
        daemonRpc.AddLocalRpcTarget(daemon);
        daemonRpc.StartListening();
        clientRpc.StartListening();
        daemon.SetRpcContext(daemonRpc);

        var waiting = BrowserSignIn.RunAsync("pat@example.test", async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }, CancellationToken.None);

        var notice = await started.Task.WaitAsync(limit);
        var id = notice.GetProperty("id").GetString()!;
        Assert.Equal("pat@example.test", notice.GetProperty("username").GetString());
        Assert.Equal(5, notice.GetProperty("timeLimitMinutes").GetInt32());
        Assert.False((await clientRpc.InvokeAsync<CancelBrowserSignInResponse>("auth/cancelBrowserSignIn", "another")).Cancelled);
        Assert.False(waiting.IsCompleted);

        Assert.True((await clientRpc.InvokeAsync<CancelBrowserSignInResponse>("auth/cancelBrowserSignIn", id)).Cancelled);

        var stopped = await Assert.ThrowsAsync<AuthenticationException>(() => waiting.WaitAsync(limit));
        Assert.Equal("Operation.Cancelled", stopped.ErrorCode);
        Assert.Equal(id, (await ended.Task.WaitAsync(limit)).GetProperty("id").GetString());
    }

    [Fact]
    public void AStoppedDaemonIsNotTold()
    {
        using var auth = new ServiceCollection().AddAuthServices().BuildServiceProvider();
        using var rpc = new JsonRpc(new MemoryStream());
        var daemon = new RpcMethodHandler(Mock.Of<IDaemonConnectionPoolManager>(), auth);
        daemon.SetRpcContext(rpc);
        Assert.NotNull(BrowserSignIn.Opening);

        daemon.Dispose();

        Assert.Null(BrowserSignIn.Opening);
    }
}
