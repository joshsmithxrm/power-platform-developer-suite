using System.Text.RegularExpressions;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;
using PPDS.Auth.Credentials;
using PPDS.Internal;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

/// <summary>A browser sign-in said nothing the user could see and waited without a limit. Runs alone: the hooks are process-wide.</summary>
[Collection(InteractiveSignInGuardCollection.Name)]
public sealed class BrowserSignInTests : IDisposable
{
    private readonly List<string> _output = [];
    private BrowserSignIn? _announced;

    public BrowserSignInTests()
    {
        AuthenticationOutput.Writer = _output.Add;
        BrowserSignIn.Opening = signIn => _announced = signIn;
    }

    public void Dispose()
    {
        AuthenticationOutput.Reset();
        BrowserSignIn.Opening = null;
    }

    private static async Task<string> NobodySignsIn(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return "token";
    }

    [Fact]
    public async Task ItIsAnnouncedBeforeTheBrowserOpens_AndEndsWithTheSignIn()
    {
        var token = await BrowserSignIn.RunAsync("pat@example.test", _ =>
        {
            Assert.Equal("pat@example.test", _announced?.Username);
            Assert.False(_announced!.Ended.IsCompleted);
            Assert.Contains(_output, line => line.Contains("browser window") && line.Contains("another screen"));
            Assert.Contains(_output, line => line.Contains("5 minutes"));
            return Task.FromResult("token");
        }, CancellationToken.None);

        Assert.Equal("token", token);
        Assert.True(_announced!.Ended.IsCompletedSuccessfully);
        _announced.Cancel(); // Too late, and harmless.
    }

    [Fact]
    public async Task CancelStopsTheWait()
    {
        var waiting = BrowserSignIn.RunAsync(null, NobodySignsIn, CancellationToken.None);
        Assert.Null(_announced!.Username);
        _announced.Cancel();

        await AssertStopped(waiting, "Operation.Cancelled", "cancelled");
    }

    [Fact]
    public async Task CancelStopsTheWait_WhenTheBrowserListenerDoesNot()
    {
        var waiting = BrowserSignIn.RunAsync(null, _ => new TaskCompletionSource<string>().Task, CancellationToken.None);
        _announced!.Cancel();

        await AssertStopped(waiting, "Operation.Cancelled", "cancelled");
    }

    [Fact]
    public async Task TheTimeLimitStopsTheWait_AndSaysSo()
        => await AssertStopped(
            BrowserSignIn.RunAsync(null, NobodySignsIn, CancellationToken.None, TimeSpan.FromMilliseconds(50)),
            "Auth.SignInTimedOut", "within 5 minutes");

    [Fact]
    public async Task ASignInDeclinedInTheBrowserIsCancelled()
        => await AssertStopped(
            BrowserSignIn.RunAsync<string>(null, _ => throw new MsalClientException("authentication_canceled", "User canceled authentication."), CancellationToken.None),
            "Operation.Cancelled", "cancelled");

    [Fact]
    public async Task TheCallersOwnCancelStaysACancel()
    {
        using var caller = new CancellationTokenSource();
        var waiting = BrowserSignIn.RunAsync(null, NobodySignsIn, caller.Token);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(_announced!.Ended.IsCompleted);
    }

    [Fact]
    public async Task AnotherFailureStaysAsItIs()
        => await Assert.ThrowsAsync<MsalServiceException>(() => BrowserSignIn.RunAsync<string>(
            null, _ => throw new MsalServiceException("invalid_client", "AADSTS7000218: No.", 401), CancellationToken.None));

    /// <summary>What the browser passes on is shown as such: with Microsoft's number if it has one, never as PPDS's own words.</summary>
    [Theory]
    [InlineData("error=access_denied&error_description=AADSTS65004%3A+Some+text.", true, "(AADSTS65004)")]
    [InlineData("error=temporarily_unavailable&error_description=Some+text.", true, "The browser reported")]
    [InlineData("error=login_required&error_description=Some+text.", true, "The browser reported")]
    [InlineData("code=made-up", false, "did not belong to this sign-in")]
    public async Task TheTextOfTheBrowsersAnswerIsNotRepeated(string answer, bool rightState, string message)
    {
        var app = PublicClientApplicationBuilder.Create("00000000-0000-0000-0000-000000000001")
            .WithAuthority("https://login.microsoftonline.com/organizations").WithInstanceDiscovery(false)
            .WithRedirectUri("http://localhost").Build();
        var browser = new Browser(answer, rightState);

        var failed = await Assert.ThrowsAsync<AuthenticationException>(() => BrowserSignIn.RunAsync(
            null, app.AcquireTokenInteractive(["https://org.example.test/.default"]).WithCustomWebUi(browser).ExecuteAsync, CancellationToken.None));

        Assert.NotNull(browser.State);
        Assert.Contains(message, failed.Message);
        Assert.DoesNotContain("Some text", failed.Message);
        Assert.DoesNotContain(browser.State, failed.Message);
        Assert.IsAssignableFrom<MsalException>(failed.InnerException);
    }

    /// <summary>MSAL's own handling of an answer, without a browser or a network.</summary>
    private sealed class Browser(string answer, bool rightState) : ICustomWebUi
    {
        public string? State { get; private set; }

        public Task<Uri> AcquireAuthorizationCodeAsync(Uri authorizationUri, Uri redirectUri, CancellationToken cancellationToken)
        {
            State = Regex.Match(authorizationUri.Query, "[?&]state=([^&]+)").Groups[1].Value;
            return Task.FromResult(new Uri($"{redirectUri.GetLeftPart(UriPartial.Path)}?{answer}&state={(rightState ? State : "another")}"));
        }
    }

    /// <summary>A new way to open the browser must not wait without a limit again.</summary>
    [Fact]
    public void EveryBrowserSignInGoesThroughIt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "PPDS.sln")))
            root = root.Parent ?? throw new DirectoryNotFoundException("PPDS.sln");

        var opening = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root.FullName, "src", "PPDS.Auth"), "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var count = Regex.Count(text, @"\.AcquireTokenInteractive\(");
            Assert.True(count == Regex.Count(text, @"BrowserSignIn\.RunAsync\("), file);
            opening += count;
        }

        Assert.Equal(3, opening);
    }

    private async Task AssertStopped(Task<string> waiting, string code, string message)
    {
        var stopped = await Assert.ThrowsAsync<AuthenticationException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(code, stopped.ErrorCode);
        Assert.Contains(message, stopped.Message);
        Assert.True(InteractiveSignInGuard.IsFinalSignInFailure(stopped), "The pool would open the browser again.");
        Assert.True(_announced!.Ended.IsCompleted);
    }
}
