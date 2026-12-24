using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using PPDS.Internal;

namespace PPDS.Auth.Credentials;

/// <summary>
/// One wait for a person to sign in with the system browser. It ends when they do, after <see cref="TimeLimit"/>,
/// or when the caller or the host stops it.
/// </summary>
public sealed class BrowserSignIn
{
    internal const string TimedOutCode = "Auth.SignInTimedOut";
    internal const string CancelledCode = "Operation.Cancelled";
    internal const string TimedOutMessage =
        "The sign-in was not finished within 5 minutes, so PPDS stopped waiting. Try again to start a new sign-in.";

    private static volatile Action<BrowserSignIn>? _opening;

    private readonly CancellationTokenSource _stop;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private BrowserSignIn(string? username, CancellationTokenSource stop)
    {
        Username = username;
        _stop = stop;
    }

    /// <summary>How long PPDS waits for the person.</summary>
    public static TimeSpan TimeLimit { get; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Called just before a browser window opens, for a host whose user does not see <see cref="AuthenticationOutput"/>.
    /// It must return at once. Null by default.
    /// </summary>
    public static Action<BrowserSignIn>? Opening
    {
        get => _opening;
        set => _opening = value;
    }

    /// <summary>The user who has to sign in, or null when any user may.</summary>
    public string? Username { get; }

    /// <summary>Completes when the wait is over, whatever the outcome.</summary>
    public Task Ended => _ended.Task;

    /// <summary>Stops the wait. Does nothing when it is over.</summary>
    public void Cancel()
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The sign-in ended meanwhile.
        }
    }

    /// <summary>Says that a browser window opens, and waits for <paramref name="signIn"/> within the limit.</summary>
    /// <param name="username">The user who has to sign in, if it is known.</param>
    /// <param name="signIn">Opens the browser and waits. Its token stops the wait.</param>
    /// <param name="cancellationToken">The caller's token. Stopping it ends in <see cref="OperationCanceledException"/>.</param>
    /// <param name="timeLimit">For tests. <see cref="TimeLimit"/> when left out.</param>
    internal static async Task<T> RunAsync<T>(
        string? username,
        Func<CancellationToken, Task<T>> signIn,
        CancellationToken cancellationToken,
        TimeSpan? timeLimit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = new CancellationTokenSource();
        using var limit = new CancellationTokenSource(timeLimit ?? TimeLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token, limit.Token);
        var wait = new BrowserSignIn(string.IsNullOrWhiteSpace(username) ? null : username, stop);

        AuthenticationOutput.WriteLine();
        AuthenticationOutput.WriteLine("Opening a browser window to sign in. It can be behind other windows or on another screen.");
        AuthenticationOutput.WriteLine($"Waiting up to {TimeLimit.TotalMinutes:0} minutes for the sign-in...");

        try
        {
            _opening?.Invoke(wait);
            // WaitAsync, so that the wait ends even if the browser's listener is slow to stop.
            return await signIn(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or MsalClientException
            && linked.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw stop.IsCancellationRequested ? Cancelled(ex) : TimedOut(ex);
        }
        catch (MsalClientException ex) when (ex.ErrorCode == MsalError.AuthenticationCanceledError)
        {
            // Declined on the sign-in page.
            throw Cancelled(ex);
        }
        catch (MsalClientException ex) when (ex.ErrorCode == MsalError.StateMismatchError)
        {
            throw new AuthenticationException(
                "The answer from the browser did not belong to this sign-in, so PPDS did not accept it. Try again.", ex);
        }
        catch (MsalServiceException ex) when (ex is { StatusCode: 0, InnerException: null })
        {
            // Not an answer of the sign-in service, but what the browser passed on. Its text is not PPDS's to repeat.
            var number = Regex.Match(ex.Message, @"\bAADSTS\d{5,8}\b");
            throw new AuthenticationException(
                $"The browser reported that the sign-in failed{(number.Success ? $" ({number.Value})" : "")}. The page in the browser gives the reason. Try again.", ex);
        }
        finally
        {
            wait._ended.TrySetResult();
        }
    }

    internal static AuthenticationException TimedOut(Exception? cause = null) => Final(TimedOutMessage, TimedOutCode, cause);

    private static AuthenticationException Cancelled(Exception cause) => Final("The sign-in was cancelled.", CancelledCode, cause);

    /// <summary>The pool must not answer this with another sign-in.</summary>
    private static AuthenticationException Final(string message, string code, Exception? cause)
        => new(message, code, cause) { Data = { [InteractiveSignInGuard.NoRetryKey] = true } };
}
