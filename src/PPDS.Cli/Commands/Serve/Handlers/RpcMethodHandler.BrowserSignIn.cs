using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PPDS.Auth.Credentials;
using StreamJsonRpc;

namespace PPDS.Cli.Commands.Serve.Handlers;

/// <summary>
/// Tells the client that a browser window opened for a sign-in, whichever request needed it, and lets it stop the wait.
/// </summary>
public partial class RpcMethodHandler
{
    private readonly ConcurrentDictionary<string, BrowserSignIn> _browserSignIns = new();

    // BrowserSignIn.Opening: must return at once, so nothing here is awaited.
    private void AnnounceBrowserSignIn(BrowserSignIn signIn) => _ = AnnounceBrowserSignInAsync(signIn);

    private async Task AnnounceBrowserSignInAsync(BrowserSignIn signIn)
    {
        if (_rpc is not { } rpc)
            return;

        var id = Guid.NewGuid().ToString("N");
        _browserSignIns[id] = signIn;
        try
        {
            await rpc.NotifyAsync("auth/browserSignIn", new BrowserSignInNotification
            {
                Id = id,
                Username = signIn.Username,
                TimeLimitMinutes = (int)BrowserSignIn.TimeLimit.TotalMinutes,
            });
            await signIn.Ended;
            await rpc.NotifyAsync("auth/browserSignInEnded", new BrowserSignInEndedNotification { Id = id });
        }
        catch (Exception ex)
        {
            // The client can disconnect during a sign-in. The time limit still ends it.
            _logger.LogDebug(ex, "The client was not told about a browser sign-in");
        }
        finally
        {
            _browserSignIns.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Stops the wait that <c>auth/browserSignIn</c> announced. The request that needed the sign-in then fails with
    /// <c>Operation.Cancelled</c>.
    /// </summary>
    /// <param name="id">The id from the announcement.</param>
    [JsonRpcMethod("auth/cancelBrowserSignIn")]
    public Task<CancelBrowserSignInResponse> AuthCancelBrowserSignInAsync(string id)
    {
        var found = _browserSignIns.TryGetValue(id, out var signIn);
        signIn?.Cancel();
        return Task.FromResult(new CancelBrowserSignInResponse { Cancelled = found });
    }
}

/// <summary>A browser window opens and PPDS waits for the sign-in.</summary>
public class BrowserSignInNotification
{
    /// <summary>Names this wait in <c>auth/cancelBrowserSignIn</c> and <c>auth/browserSignInEnded</c>.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>The user who has to sign in. Left out when any user may, as for a new profile.</summary>
    [JsonPropertyName("username")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; set; }

    /// <summary>How long PPDS waits.</summary>
    [JsonPropertyName("timeLimitMinutes")]
    public int TimeLimitMinutes { get; set; }
}

/// <summary>The wait is over, whatever the outcome.</summary>
public class BrowserSignInEndedNotification
{
    /// <summary>The id from <c>auth/browserSignIn</c>.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";
}

/// <summary>Response for <c>auth/cancelBrowserSignIn</c>.</summary>
public class CancelBrowserSignInResponse
{
    /// <summary>False when that sign-in was already over.</summary>
    [JsonPropertyName("cancelled")]
    public bool Cancelled { get; set; }
}
