using FluentAssertions;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;
using ProfileEnvironment = PPDS.Auth.Profiles.EnvironmentInfo;

namespace PPDS.Mcp.Tests.Infrastructure;

[Trait("Category", "Unit")]
public sealed class McpEnvironmentSelectionTests
{
    private const string Initial = "https://initial.example.test";
    private const string Next = "https://next.example.test";

    [Theory]
    [InlineData("https://blocked.example.test")]
    [InlineData("http://127.0.0.1")]
    [InlineData("blocked.crm.dynamics.com")]
    [InlineData("https://initial.example.test@evil.test")]
    [InlineData("https://initial.example.test?secret=1")]
    [InlineData("https://initial.example.test#fragment")]
    [InlineData("ftp://initial.example.test")]
    [InlineData("https:///bad")]
    [InlineData("//blocked.crm.dynamics.com")]
    public async Task RejectedUrl_DoesNotResolveOrSwitch(string identifier)
    {
        using var fixture = new Fixture();
        using var context = await fixture.CreateAsync();
        var action = () => new EnvSelectTool(context).ExecuteAsync(identifier);
        await action.Should().ThrowAsync<McpException>();
        fixture.DirectCalls.Should().Be(0);
        fixture.DiscoveryCalls.Should().Be(0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
        fixture.Credentials.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("HTTPS://INITIAL.EXAMPLE.TEST/", Initial)]
    [InlineData("https://next.example.test/", Next)]
    [InlineData("allowed.crm.dynamics.com", "https://allowed.crm.dynamics.com")]
    public async Task AllowedUrl_UsesCapturedProfileAndNormalizedTarget(string identifier, string target)
    {
        using var fixture = new Fixture();
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next, "https://allowed.crm.dynamics.com"] });
        fixture.Profile.Username = "replacement@invalid.test";
        await fixture.Store.SaveAsync(fixture.Collection);
        var result = await new EnvSelectTool(context).ExecuteAsync(identifier);
        result.Url.Should().Be(target);
        fixture.DirectCalls.Should().Be(1);
        fixture.DiscoveryCalls.Should().Be(0);
        fixture.ObservedProfile!.Username.Should().Be("original@invalid.test");
        fixture.ObservedUrl.Should().Be(target);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(target);
        (await fixture.Store.LoadAsync()).ActiveProfile!.Environment!.Url.Should().Be(Initial);
    }

    [Theory]
    [InlineData(true, AuthMethod.InteractiveBrowser)]
    [InlineData(false, AuthMethod.InteractiveBrowser)]
    [InlineData(true, AuthMethod.ClientSecret)]
    [InlineData(false, AuthMethod.ClientSecret)]
    public async Task NameSelection_UsesDiscoveryOnly(bool allowed, AuthMethod method)
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = method;
        fixture.Discovered = [new() { FriendlyName = "Next QA", UniqueName = "next-qa", ApiUrl = Next }];
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = allowed ? [Next] : [] });
        var tool = new EnvSelectTool(context);
        if (allowed)
        {
            var result = await tool.ExecuteAsync("Next QA");
            result.Url.Should().Be(Next);
            result.ResolutionMethod.Should().Be(method == AuthMethod.ClientSecret ? "BapDiscovery" : "GlobalDiscovery");
        }
        else
        {
            var action = () => tool.ExecuteAsync("Next QA");
            await action.Should().ThrowAsync<McpException>();
        }
        fixture.DirectCalls.Should().Be(0);
        fixture.DiscoveryCalls.Should().Be(1);
        fixture.Credentials.VerifyNoOtherCalls();
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(allowed ? Next : Initial);
    }

    [Theory]
    [InlineData("qa", "QA")]
    [InlineData("QA", "QA")]
    public async Task AmbiguousName_DoesNotSwitch(string firstName, string secondName)
    {
        using var fixture = new Fixture();
        fixture.Discovered = [new() { FriendlyName = firstName, ApiUrl = Next }, new() { FriendlyName = secondName, ApiUrl = "https://another.example.test" }];
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next, "https://another.example.test"] });
        var action = () => new EnvSelectTool(context).ExecuteAsync("QA");
        var ex = (await action.Should().ThrowAsync<McpException>()).Which;
        using var payload = System.Text.Json.JsonDocument.Parse(ex.Message);
        payload.RootElement.GetProperty("errorCode").GetString().Should().Be("Connection.AmbiguousEnvironment");
        fixture.DirectCalls.Should().Be(0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_DoesNotSwitch(bool duringResolution)
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        fixture.DuringDirectResolution = () => cancellation.Cancel();
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });
        if (!duringResolution) cancellation.Cancel();
        var action = () => new EnvSelectTool(context).ExecuteAsync(Next, cancellation.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
        fixture.DirectCalls.Should().Be(duringResolution ? 1 : 0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Fact]
    public async Task ResolvedDifferentTarget_IsRejected()
    {
        using var fixture = new Fixture();
        fixture.ReturnedUrl = "https://disallowed.example.test";
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });
        var action = () => new EnvSelectTool(context).ExecuteAsync(Next);
        await action.Should().ThrowAsync<McpException>();
        fixture.DirectCalls.Should().Be(1);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Fact]
    public async Task DiscoveryCancellation_DoesNotSwitch()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Discovered = [new() { FriendlyName = "Next QA", ApiUrl = Next }];
        fixture.DuringDiscovery = () => cancellation.Cancel();
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });
        var action = () => new EnvSelectTool(context).ExecuteAsync("Next QA", cancellation.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
        fixture.DiscoveryCalls.Should().Be(1);
        fixture.DirectCalls.Should().Be(0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Fact]
    public async Task UnknownName_IsEnvironmentNotFound_NotInternal()
    {
        // #1719: a name no discovered environment matches is reported as not found, not as Operation.Internal.
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = AuthMethod.InteractiveBrowser;
        fixture.Discovered = [new() { FriendlyName = "Next QA", UniqueName = "next-qa", ApiUrl = Next }];
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var action = () => new EnvSelectTool(context).ExecuteAsync("zzz");

        var ex = (await action.Should().ThrowAsync<McpException>()).Which;
        using var payload = System.Text.Json.JsonDocument.Parse(ex.Message);
        payload.RootElement.GetProperty("errorCode").GetString().Should().Be("Connection.EnvironmentNotFound");
        payload.RootElement.GetProperty("userMessage").GetString().Should()
            .StartWith("Environment 'zzz' not found.").And.EndWith("Use ppds_env_list to see all environments.");
        fixture.DiscoveryCalls.Should().Be(1);
        fixture.DirectCalls.Should().Be(0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    // #1834: a part of one environment's name or URL, even an allowed one, selects nothing.
    [Theory]
    [InlineData("Next")]
    [InlineData("next.example")]
    public async Task PartialName_IsEnvironmentNotFound_AndDoesNotSwitch(string identifier)
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = AuthMethod.InteractiveBrowser;
        fixture.Discovered = [new() { FriendlyName = "Next QA", UniqueName = "next-qa", ApiUrl = Next }];
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var action = () => new EnvSelectTool(context).ExecuteAsync(identifier);

        var ex = (await action.Should().ThrowAsync<McpException>()).Which;
        using var payload = System.Text.Json.JsonDocument.Parse(ex.Message);
        payload.RootElement.GetProperty("errorCode").GetString().Should().Be("Connection.EnvironmentNotFound");
        payload.RootElement.GetProperty("userMessage").GetString().Should().Contain($"Next QA ({Next})");
        fixture.DirectCalls.Should().Be(0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Fact]
    public async Task DuplicateName_IsAmbiguousEnvironment_ListingBoth()
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = AuthMethod.InteractiveBrowser;
        fixture.Discovered = [new() { FriendlyName = "QA", ApiUrl = Next }, new() { FriendlyName = "QA", ApiUrl = "https://another.example.test" }];
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next, "https://another.example.test"] });

        var action = () => new EnvSelectTool(context).ExecuteAsync("qa");

        var ex = (await action.Should().ThrowAsync<McpException>()).Which;
        using var payload = System.Text.Json.JsonDocument.Parse(ex.Message);
        payload.RootElement.GetProperty("errorCode").GetString().Should().Be("Connection.AmbiguousEnvironment");
        payload.RootElement.GetProperty("userMessage").GetString().Should()
            .Contain($"QA ({Next})").And.Contain("QA (https://another.example.test)");
        fixture.DirectCalls.Should().Be(0);
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Fact]
    public async Task UnsupportedNameAuthentication_DoesNotResolve()
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = AuthMethod.ManagedIdentity;
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });
        var action = () => new EnvSelectTool(context).ExecuteAsync("Next QA");
        await action.Should().ThrowAsync<McpException>();
        fixture.DiscoveryCalls.Should().Be(0);
        fixture.DirectCalls.Should().Be(0);
        fixture.Credentials.VerifyNoOtherCalls();
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    private static async Task<(string Code, string Message)> ErrorOf(Func<Task> call)
    {
        var ex = (await call.Should().ThrowAsync<McpException>()).Which;
        using var payload = System.Text.Json.JsonDocument.Parse(ex.Message);
        return (payload.RootElement.GetProperty("errorCode").GetString()!, payload.RootElement.GetProperty("userMessage").GetString()!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnvironmentThatIsNotAllowed_IsRefusedWithWhatToDo(bool someAllowed)
    {
        using var fixture = new Fixture();
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = someAllowed ? [Next] : [] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync("https://blocked.example.test"));

        code.Should().Be("Operation.NotSupported");
        message.Should().Contain("may not switch to 'https://blocked.example.test'").And.Contain("--allowed-env https://blocked.example.test");
        message.Should().Contain(someAllowed ? $"It may switch to: {Next}." : "started without --allowed-env");
        fixture.DirectCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(AuthMethod.CertificateStore)]
    [InlineData(AuthMethod.CertificateFile)]
    [InlineData(AuthMethod.ClientSecret)]
    [InlineData(AuthMethod.ManagedIdentity)]
    public async Task List_WithAProfileThatCannotList_SaysWhyAndWhatIsAllowed(AuthMethod method)
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = method;
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvListTool(context).ExecuteAsync());

        code.Should().Be("Operation.NotSupported");
        message.Should().Contain($"signs in with {method}").And.Contain($"The session uses {Initial}.").And.Contain($"It may switch to: {Next}.");
        fixture.Credentials.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NameLookup_WithASignInThatCannotLookUp_AsksForTheUrl()
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = AuthMethod.ManagedIdentity;
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync("Next QA"));

        code.Should().Be("Operation.NotSupported");
        message.Should().Contain("Give ppds_env_select the full URL").And.Contain(Next);
    }

    [Theory]
    [InlineData("Auth.BapApiForbidden", "not registered as a Power Platform management application")]
    [InlineData("Auth.BapApiUnauthorized", "did not accept its sign-in")]
    [InlineData("Auth.BapApiTimeout", "did not answer in time")]
    [InlineData("Auth.BapApiError", "could not be read")]
    public async Task NameLookupThatFailed_SaysWhy_WithoutTheServersText(string failure, string reason)
    {
        using var fixture = new Fixture();
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var error = context.LookupFailed(new AuthenticationException("SENTINEL server text", failure));

        error.ErrorCode.Should().Be("Connection.DiscoveryFailed");
        error.UserMessage.Should().Contain(reason).And.Contain("Give ppds_env_select the full URL").And.NotContain("SENTINEL");
        fixture.Log.Messages.Should().ContainSingle().Which.Should().Contain("SENTINEL server text");
    }

    [Theory]
    [InlineData("Auth.InteractiveSignInBlocked")]
    [InlineData("Auth.TokenCacheUnavailable")]
    [InlineData("Auth.WrongAccount")]
    public async Task SignInThatWasRefused_KeepsItsCodeAndMessage(string refusal)
    {
        using var fixture = new Fixture { DirectFailure = "Run 'ppds auth create' to sign in again.", DirectFailureCode = refusal };
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync(Next));

        code.Should().Be(refusal);
        message.Should().Be("Run 'ppds auth create' to sign in again.");
        fixture.Log.Messages.Should().BeEmpty();
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Theory]
    [InlineData(AuthMethod.InteractiveBrowser, true)]
    [InlineData(AuthMethod.CertificateStore, false)]
    public async Task UnknownName_SuggestsTheListOnlyToAProfileThatCanList(AuthMethod method, bool suggested)
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = method;
        fixture.Discovered = [new() { FriendlyName = "Next QA", UniqueName = "next-qa", ApiUrl = Next }];
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync("zzz"));

        code.Should().Be("Connection.EnvironmentNotFound");
        message.Contains("ppds_env_list", StringComparison.Ordinal).Should().Be(suggested);
        message.Should().Contain($"Next QA ({Next})");
    }

    [Fact]
    public async Task ConnectionThatFailed_SaysSo_WithoutTheServersText()
    {
        using var fixture = new Fixture { DirectFailure = "SENTINEL server text; ClientSecret=hidden-value;" };
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync(Next));

        code.Should().Be("Connection.Failed");
        message.Should().Contain($"Could not connect to '{Next}'").And.Contain("has access").And.NotContain("SENTINEL");
        fixture.Log.Messages.Should().ContainSingle().Which.Should().Contain("SENTINEL server text").And.NotContain("hidden-value");
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionToAnHttpAddressThatFailed_NamesTheHttpsAddressThatWasTried(bool keyringLibraryIsMissing)
    {
        using var fixture = new Fixture
        {
            DirectFailure = "SENTINEL",
            DirectFailureCause = keyringLibraryIsMissing
                ? new AuthenticationException("Install the package libsecret-1-0", "Auth.CredentialStoreFailure", new DllNotFoundException("paths"))
                : null
        };
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync(Next.Replace("https://", "http://", StringComparison.Ordinal)));

        code.Should().Be("Connection.Failed");
        message.Should().Contain($"Could not connect to '{Next}'").And.NotContain("http://");
        fixture.Log.Messages.Should().NotContain(m => m.Contains("http://", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConnectionThatFailedForWantOfTheKeyringLibrary_SaysWhatToInstall()
    {
        using var fixture = new Fixture
        {
            DirectFailure = "SENTINEL",
            DirectFailureCode = "Connection.Failed",
            DirectFailureCause = new AuthenticationException("Install the package libsecret-1-0", "Auth.CredentialStoreFailure", new DllNotFoundException("paths"))
        };
        using var context = await fixture.CreateAsync(new() { AllowedEnvironments = [Next] });

        var (code, message) = await ErrorOf(() => new EnvSelectTool(context).ExecuteAsync(Next));

        code.Should().Be("Connection.Failed");
        message.Should().Contain("the environment was not changed. Install the package libsecret-1-0").And.NotContain("paths").And.NotContain("SENTINEL");
        (await context.GetActiveProfileAsync()).Environment!.Url.Should().Be(Initial);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-env-selection-" + Guid.NewGuid().ToString("N"));
        public ProfileStore Store { get; }
        public AuthProfile Profile { get; } = new() { Index = 1, Name = "fixture", Username = "original@invalid.test", Environment = new() { Url = Initial } };
        public ProfileCollection Collection { get; }
        public Mock<ISecureCredentialStore> Credentials { get; } = new(MockBehavior.Strict);
        public IReadOnlyList<DiscoveredEnvironment> Discovered { get; set; } = [];
        public int DirectCalls { get; private set; }
        public int DiscoveryCalls { get; private set; }
        public AuthProfile? ObservedProfile { get; private set; }
        public string? ObservedUrl { get; private set; }
        public string? ReturnedUrl { get; set; }
        public string? DirectFailure { get; init; }
        public string? DirectFailureCode { get; init; }
        public Exception? DirectFailureCause { get; init; }
        public RecordingLoggerFactory Log { get; } = new();
        public Action? DuringDirectResolution { get; set; }
        public Action? DuringDiscovery { get; set; }

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            Store = new(Path.Combine(_directory, "profiles.json"));
            Collection = new() { Profiles = [Profile], ActiveProfileIndex = 1 };
        }

        public async Task<McpToolContext> CreateAsync(McpSessionOptions? options = null)
        {
            await Store.SaveAsync(Collection);
            var context = new McpToolContext(Store, Credentials.Object, options ?? new(), Log)
            {
                DirectEnvironmentResolver = (profile, url, _) =>
                {
                    DirectCalls++;
                    ObservedProfile = profile;
                    ObservedUrl = url;
                    DuringDirectResolution?.Invoke();
                    if (DirectFailure is not null)
                        return Task.FromResult(EnvironmentResolutionResult.Failed(DirectFailure, DirectFailureCode, DirectFailureCause));
                    return Task.FromResult(EnvironmentResolutionResult.Succeeded(new ProfileEnvironment { Url = ReturnedUrl ?? url }, ResolutionMethod.DirectConnection));
                },
                EnvironmentDiscovery = (_, _) =>
                {
                    DiscoveryCalls++;
                    DuringDiscovery?.Invoke();
                    return Task.FromResult(Discovered);
                }
            };
            await context.InitializeAsync();
            return context;
        }

        public void Dispose()
        {
            Store.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
