using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Internal;
using Xunit;

namespace PPDS.Auth.Tests.Credentials;

/// <summary>
/// #2155: a profile signed in as the first cached account of its tenant, and recorded that account. These tests run the
/// real MSAL library against a sign-in server in memory, so no request leaves the process.
/// </summary>
/// <remarks>The class turns the sign-in block off, as this collection may: a device code from that server shows and opens nothing.</remarks>
[Collection(InteractiveSignInGuardCollection.Name)]
public sealed class ProfileAccountTests : IDisposable
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string OtherTenant = "22222222-2222-2222-2222-222222222222";
    private const string Url = "https://org.example.test";

    private static readonly User Admin = new("admin@example.test", "aaaaaaaa-0000-0000-0000-000000000001", Tenant);
    private static readonly User Worker = new("worker@example.test", "bbbbbbbb-0000-0000-0000-000000000002", Tenant);

    private readonly SignInServer _server = new();
    private readonly IPublicClientApplication _msal;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly Dictionary<string, string?> _previous = new();

    public ProfileAccountTests()
    {
        _msal = PublicClientApplicationBuilder.Create(MsalClientBuilder.MicrosoftPublicClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, "organizations")
            .WithInstanceDiscovery(false)
            .WithHttpClientFactory(_server)
            .Build();
        Set(ProfilePaths.ConfigDirEnvVar, _directory.FullName);
        Set("PPDS_NO_INTERACTIVE_SIGN_IN", null);
        Set("CI", "true"); // PowerPlatformTokenProvider then uses a device code instead of a browser
        AppContext.SetSwitch(InteractiveSignInGuard.SwitchName, false);
    }

    public void Dispose()
    {
        AppContext.SetSwitch(InteractiveSignInGuard.SwitchName, true);
        foreach (var (name, value) in _previous)
            Environment.SetEnvironmentVariable(name, value);
        _directory.Delete(true);
        _server.Dispose();
    }

    public enum Flow { Browser, DeviceCode, Discovery, PowerPlatform }

    public static TheoryData<Flow, bool> EveryFlowForBothUsers()
    {
        var data = new TheoryData<Flow, bool>();
        foreach (var flow in Enum.GetValues<Flow>())
        {
            data.Add(flow, true);
            data.Add(flow, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryFlowForBothUsers))]
    public async Task OfTwoAccountsInOneTenant_TheProfilesOwnIsUsed(Flow flow, bool admin)
    {
        await SignedInBefore(Admin, Worker);
        var (own, other) = admin ? (Admin, Worker) : (Worker, Admin);

        // Without an account id, and with the other user's, which an earlier version could record.
        foreach (var recorded in new[] { null, other.HomeAccountId })
        {
            using var client = Create(flow, Profile(own, recorded));

            Assert.Equal(own.Token, await client.GetToken());
            Assert.Contains(client.HomeAccountId, new[] { own.HomeAccountId, null });
        }
        Assert.Equal(2, _server.SignIns);
    }

    [Theory]
    [InlineData(Flow.Browser)]
    [InlineData(Flow.DeviceCode)]
    [InlineData(Flow.Discovery)]
    [InlineData(Flow.PowerPlatform)]
    public async Task ASignInAsAnotherUser_IsRefused_AndNotRecorded(Flow flow)
    {
        await SignedInBefore(Admin);
        _server.Next = Admin;
        using var client = Create(flow, Profile(Worker));

        var refusal = await Assert.ThrowsAsync<AuthenticationException>(client.GetToken);

        Assert.Equal("Auth.WrongAccount", refusal.ErrorCode);
        Assert.Contains($"signed in as '{Admin.Name}', but the profile is for '{Worker.Name}', so this account was not used", refusal.Message);
        Assert.True(InteractiveSignInGuard.IsFinalSignInFailure(refusal), "the pool must not ask again");
        Assert.Null(client.HomeAccountId);
        Assert.Equal(2, _server.SignIns);

        _server.Next = Worker;
        Assert.Equal(Worker.Token, await client.GetToken());
        Assert.Equal(Worker.HomeAccountId, client.HomeAccountId ?? Worker.HomeAccountId);
    }

    [Theory]
    [InlineData(Flow.Browser)]
    [InlineData(Flow.DeviceCode)]
    [InlineData(Flow.Discovery)]
    [InlineData(Flow.PowerPlatform)]
    public async Task ARenamedUserAndAGuest_AreStillThatUser(Flow flow)
    {
        var renamed = Worker with { Name = "new-name@example.test" };
        _server.Next = renamed;
        using (var client = Create(flow, Profile(Worker)))
            Assert.Equal(renamed.Token, await client.GetToken());

        // A guest's object ID in the profile's tenant is not the one of the home tenant.
        var guest = new User("guest@example.test", "cccccccc-0000-0000-0000-000000000003", OtherTenant);
        var profile = Profile(guest);
        profile.TenantId = Tenant;
        profile.ObjectId = "dddddddd-0000-0000-0000-000000000004";
        _server.Next = guest;
        using (var client = Create(flow, profile))
            Assert.Equal(guest.Token, await client.GetToken());

        using (var client = Create(flow, profile))
            Assert.Equal(guest.Token, await client.GetToken());
        Assert.Equal(2, _server.SignIns);
    }

    /// <summary>
    /// The profile's user was renamed, and the old name went to someone else. MSAL returns accounts in no fixed order,
    /// so each case has several new users.
    /// </summary>
    [Theory]
    [InlineData(Flow.Browser)]
    [InlineData(Flow.DeviceCode)]
    [InlineData(Flow.Discovery)]
    [InlineData(Flow.PowerPlatform)]
    public async Task ANameThatNowBelongsToSomeoneElse_DoesNotSelectThatUser(Flow flow)
    {
        var renamed = Worker with { Name = "new-name@example.test" };
        var successors = Enumerable.Range(1, 8).Select(n => Worker with { ObjectId = $"eeeeeeee-0000-0000-0000-{n:d12}" }).ToArray();
        await SignedInBefore(successors);

        // Only the new users are signed in: none of them is used, and a sign-in as one is refused.
        _server.Next = successors[0];
        using (var client = Create(flow, Profile(Worker, successors[0].HomeAccountId)))
        {
            var refusal = await Assert.ThrowsAsync<AuthenticationException>(client.GetToken);
            Assert.Equal("Auth.WrongAccount", refusal.ErrorCode);
            Assert.Contains("another user, who had that name before", refusal.Message);
        }

        await SignedInBefore(renamed);
        using (var client = Create(flow, Profile(Worker)))
            Assert.Equal(renamed.Token, await client.GetToken());

        // A tenant given as a domain name can't be compared, so the profile's own ID is preferred over the name.
        var byDomain = Profile(Worker);
        byDomain.TenantId = "example.test";
        var found = await MsalAccountHelper.FindAccountAsync(_msal, ExpectedAccount.Of(byDomain));
        Assert.Equal(renamed.HomeAccountId, found?.HomeAccountId.Identifier);
        Assert.Equal(successors.Length + 2, _server.SignIns);
    }

    /// <summary>'ppds auth create' signs in first and then checks the environment with the same provider.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterCreatingAProfile_TheSameAccountIsUsedForTheEnvironment(bool admin)
    {
        await SignedInBefore(Admin, Worker);
        var own = admin ? Admin : Worker;
        _server.Next = own;
        using var provider = new DeviceCodeCredentialProvider(tenantId: Tenant);
        Inject(provider);

        await GetToken(provider, "https://globaldisco.crm.dynamics.com", forceInteractive: true);

        Assert.Equal(own.Token, await GetToken(provider, Url));
        Assert.Equal(own.HomeAccountId, provider.HomeAccountId);
        Assert.Equal(3, _server.SignIns);
    }

    [Fact]
    public async Task WithoutAUser_OnlyTheTenantsSingleAccountIsTaken()
    {
        var expected = new ExpectedAccount(null, Tenant, null);
        await SignedInBefore(Admin);
        Assert.Equal(Admin.Name, (await MsalAccountHelper.FindAccountAsync(_msal, expected))?.Username);

        await SignedInBefore(Worker);
        Assert.Null(await MsalAccountHelper.FindAccountAsync(_msal, expected));
        Assert.Equal(Worker.Name, (await MsalAccountHelper.FindAccountAsync(_msal, expected with { HomeAccountId = Worker.HomeAccountId }))?.Username);
        Assert.Equal(Worker.Name, (await MsalAccountHelper.FindAccountAsync(_msal, expected with { ObjectId = Worker.ObjectId }))?.Username);
    }

    private static AuthProfile Profile(User user, string? homeAccountId = null) => new()
    {
        Name = "work",
        AuthMethod = AuthMethod.DeviceCode,
        TenantId = user.TenantId,
        Username = user.Name,
        ObjectId = user.ObjectId,
        HomeAccountId = homeAccountId
    };

    private async Task SignedInBefore(params User[] users)
    {
        foreach (var user in users)
        {
            _server.Next = user;
            await _msal.AcquireTokenWithDeviceCode([$"{Url}/.default"], _ => Task.CompletedTask).ExecuteAsync();
        }
        _server.Next = null;
    }

    private SignInClient Create(Flow flow, AuthProfile profile)
    {
        switch (flow)
        {
            case Flow.Browser:
                // The choice "use a device code" of the dialog before the browser.
                var browser = InteractiveBrowserCredentialProvider.FromProfile(profile, _ => { }, _ => PreAuthDialogResult.UseDeviceCode);
                return new(Inject(browser), () => GetToken(browser, Url), () => browser.HomeAccountId);
            case Flow.DeviceCode:
                var device = DeviceCodeCredentialProvider.FromProfile(profile, _ => { });
                return new(Inject(device), () => GetToken(device, Url), () => device.HomeAccountId);
            case Flow.Discovery:
                var discovery = GlobalDiscoveryService.FromProfile(profile, _ => { });
                Inject(discovery);
                var getToken = (Func<string, Task<string>>)Private<GlobalDiscoveryService>("CreateTokenProviderFunction")
                    .Invoke(discovery, [new Uri("https://globaldisco.crm.dynamics.com"), CancellationToken.None])!;
                return new(discovery, () => getToken(Url), () => discovery.CapturedHomeAccountId);
            default:
                var platform = PowerPlatformTokenProvider.FromProfile(profile);
                return new(Inject(platform), async () => (await platform.GetTokenForResourceAsync("https://api.example.test")).AccessToken, () => null);
        }
    }

    private static Task<string> GetToken<T>(T provider, string url, bool forceInteractive = false)
        => (Task<string>)Private<T>("GetTokenAsync").Invoke(provider, [url, forceInteractive, CancellationToken.None])!;

    private static MethodInfo Private<T>(string name) => typeof(T).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private T Inject<T>(T provider) where T : IDisposable
    {
        typeof(T).GetField("_msalClient", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(provider, _msal);
        return provider;
    }

    private void Set(string name, string? value)
    {
        _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private sealed record SignInClient(IDisposable Owner, Func<Task<string>> GetToken, Func<string?> RecordedAccount) : IDisposable
    {
        public string? HomeAccountId => RecordedAccount();
        public void Dispose() => Owner.Dispose();
    }

    private sealed record User(string Name, string ObjectId, string TenantId)
    {
        public string HomeAccountId => $"{ObjectId}.{TenantId}";
        public string Token => $"token-of-{Name}";
    }

    /// <summary>Answers device code and refresh requests. Whoever is <see cref="Next"/> signs in.</summary>
    private sealed class SignInServer : HttpMessageHandler, IMsalHttpClientFactory
    {
        private readonly Dictionary<string, User> _refreshTokens = new();
        private HttpClient? _client;

        public User? Next { get; set; }
        public int SignIns { get; private set; }

        public HttpClient GetHttpClient() => _client ??= new HttpClient(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object answer;
            if (request.RequestUri!.AbsolutePath.EndsWith("/devicecode", StringComparison.Ordinal))
            {
                answer = new
                {
                    user_code = "CODE", device_code = "device", verification_uri = "https://sign-in.example.test",
                    expires_in = 900, interval = 1, message = "Sign in"
                };
            }
            else
            {
                var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&')
                    .Select(pair => pair.Split('=')).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
                User user;
                if (form["grant_type"] == "refresh_token")
                {
                    user = _refreshTokens[form["refresh_token"]];
                }
                else
                {
                    user = Next ?? throw new InvalidOperationException("Nobody was expected to sign in.");
                    SignIns++;
                }
                _refreshTokens[user.Name] = user;
                answer = new
                {
                    token_type = "Bearer", scope = $"{Url}/.default", expires_in = 3600, access_token = user.Token, refresh_token = user.Name,
                    id_token = $"{Encode(new { alg = "none" })}.{Encode(new { oid = user.ObjectId, tid = user.TenantId, sub = user.ObjectId, preferred_username = user.Name })}.",
                    client_info = Encode(new { uid = user.ObjectId, utid = user.TenantId })
                };
            }
            return new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        }

        private static string Encode(object value)
            => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
