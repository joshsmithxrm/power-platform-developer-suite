using Microsoft.Extensions.Logging;
using PPDS.Cli.Infrastructure.Errors;
using FluentAssertions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Dataverse.Pooling;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services.Environment;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

public sealed class McpSessionSnapshotTests
{
    [Fact]
    public async Task AuthWho_AndProviderUseSameOverrideAndSwitchedTarget_WithTruthfulMetadata()
    {
        using var fixture = new Fixture();
        fixture.Profile.AuthMethod = (AuthMethod)999; // unsupported provider fails locally; no credential/token access
        fixture.Profile.Environment!.DisplayName = "Initial";
        fixture.Profile.Environment.UniqueName = "initial-unique";
        await fixture.SaveAsync();
        using var context = fixture.Context(new() { Environment = "https://override.example.test", AllowedEnvironments = ["https://next.example.test"] });
        await context.InitializeAsync();
        var tool = new AuthWhoTool(context);
        var overridden = await tool.ExecuteAsync();
        overridden.Environment!.Url.Should().Be("https://override.example.test");
        overridden.Environment.UniqueName.Should().BeNull();
        await using (var provider = await context.CreateServiceProviderAsync())
            provider.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl.Should().Be(overridden.Environment.Url);
        await context.SwitchEnvironmentAsync(new() { Url = "https://next.example.test", DisplayName = "Next", UniqueName = "next-unique", EnvironmentId = "next-id" });
        var switched = await tool.ExecuteAsync();
        switched.Environment!.Url.Should().Be("https://next.example.test");
        switched.Environment.DisplayName.Should().Be("Next");
        switched.Environment.UniqueName.Should().Be("next-unique");
        await using (var provider = await context.CreateServiceProviderAsync())
            provider.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl.Should().Be(switched.Environment.Url);
        fixture.Profile.Environment.Url.Should().Be("https://initial.example.test");
    }

    [Fact]
    public async Task StartupSnapshot_DoesNotFollowActiveProfileOrReturnedObjectChanges()
    {
        using var fixture = new Fixture();
        await fixture.SaveAsync();
        using var context = fixture.Context();
        await context.InitializeAsync();
        fixture.Profile.Username = "other@invalid.test";
        fixture.Profile.Environment!.Url = "https://other.example.test";
        fixture.Collection.ActiveProfileIndex = 99;
        await fixture.Store.SaveAsync(fixture.Collection);
        var first = await context.GetActiveProfileAsync();
        first.Username = "mutated@invalid.test";
        (await context.GetActiveProfileAsync()).Username.Should().Be("original@invalid.test");
        await using var provider = await context.CreateServiceProviderAsync();
        var connection = provider.GetRequiredService<ResolvedConnectionInfo>();
        connection.Profile.Username.Should().Be("original@invalid.test");
        connection.EnvironmentUrl.Should().Be("https://initial.example.test");
    }

    [Fact]
    public async Task MissingProfileAtStartup_DoesNotAdoptLaterProfile()
    {
        using var fixture = new Fixture();
        using var context = fixture.Context();
        await context.InitializeAsync();
        await fixture.SaveAsync();
        var act = () => context.CreateServiceProviderAsync();
        await act.Should().ThrowAsync<PpdsException>().WithMessage("*startup*restart*");
    }

    // #2065: a client got only "An internal error occurred", and the log had nothing either.
    [Theory]
    [InlineData("none", "Auth.NoActiveProfile", "ppds auth create")]
    [InlineData("unknown", "Auth.ProfileNotFound", "ppds auth list")]
    [InlineData("unreadable", "Validation.ProfilesFileInvalid", "profiles.json")]
    public async Task WithoutAProfile_ToolsSayWhy_AndTheLogSaysItOnce(string startup, string code, string text)
    {
        using var fixture = new Fixture();
        if (startup == "unknown") await fixture.SaveAsync();
        if (startup == "unreadable") await File.WriteAllTextAsync(fixture.Store.FilePath, "{ \"version\": 2, \"profiles\": [");
        var log = new RecordingLoggerFactory();
        using var context = new McpToolContext(fixture.Store, new Mock<ISecureCredentialStore>().Object,
            new McpSessionOptions { Profile = startup == "unknown" ? "missing" : null }, log);
        await context.InitializeAsync();

        foreach (var call in new Func<Task>[]
        {
            () => new AuthWhoTool(context).ExecuteAsync(),
            () => new EnvListTool(context).ExecuteAsync(),
            () => new EnvSelectTool(context).ExecuteAsync("https://next.example.test"),
            () => new QuerySqlTool(context).ExecuteAsync("SELECT name FROM account")
        })
        {
            var error = (await call.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which;
            using var payload = System.Text.Json.JsonDocument.Parse(error.Message);
            payload.RootElement.GetProperty("errorCode").GetString().Should().Be(code);
            payload.RootElement.GetProperty("userMessage").GetString().Should().Contain(text);
        }

        log.Errors.Should().ContainSingle().Which.Should().Contain(text);
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        public List<string> Errors { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Errors.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task UnreadableProfilesFileAtStartup_IsTheStartupError_AndTheFileIsKept()
    {
        using var fixture = new Fixture();
        const string broken = "{ \"version\": 2, \"profiles\": [";
        await File.WriteAllTextAsync(fixture.Store.FilePath, broken);
        using var context = fixture.Context();

        await context.InitializeAsync(); // does not throw: the server still starts

        var act = () => context.CreateServiceProviderAsync();
        (await act.Should().ThrowAsync<PpdsException>()).Which.Message
            .Should().Contain(Path.GetFullPath(fixture.Store.FilePath)).And.Contain("has not changed or deleted it");
        (await File.ReadAllTextAsync(fixture.Store.FilePath)).Should().Be(broken);
    }

    [Fact]
    public async Task ProviderInUse_KeepsItsTargetWhileALaterOneUsesTheSwitch_WithoutGlobalMutation()
    {
        using var fixture = new Fixture();
        await fixture.SaveAsync();
        using var context = fixture.Context(new() { AllowedEnvironments = ["https://next.example.test"] });
        await context.InitializeAsync();
        await using var first = await context.CreateServiceProviderAsync();
        await context.SwitchEnvironmentAsync(new() { Url = "https://next.example.test" });
        await using var second = await context.CreateServiceProviderAsync();

        first.GetRequiredService<ResolvedConnectionInfo>().EnvironmentUrl.Should().Be("https://initial.example.test");
        first.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl.Should().Be("https://initial.example.test");
        second.GetRequiredService<ResolvedConnectionInfo>().EnvironmentUrl.Should().Be("https://next.example.test");
        (await fixture.Store.LoadAsync()).ActiveProfile!.Environment!.Url.Should().Be("https://initial.example.test");
    }

    [Theory]
    [InlineData(null, false, "https://initial.example.test")]
    [InlineData("https://override.example.test", false, "https://override.example.test")]
    [InlineData(null, true, "https://next.example.test")]
    [InlineData("https://override.example.test", true, "https://next.example.test")]
    public async Task ConnectionPool_UsesTheEnvironmentAndProfileTheSessionReports(string? startupEnvironment, bool switched, string expected)
    {
        using var fixture = new Fixture();
        await fixture.SaveAsync();
        var received = new List<IConnectionSource[]>();
        var options = new McpSessionOptions { Environment = startupEnvironment, AllowedEnvironments = ["https://next.example.test"] };
        using var context = new McpToolContext(fixture.Store, Mock.Of<ISecureCredentialStore>(), options)
        {
            PoolFactory = sources =>
            {
                received.Add(sources);
                return Mock.Of<IDataverseConnectionPool>();
            }
        };
        await context.InitializeAsync();
        if (switched)
            await context.SwitchEnvironmentAsync(new() { Url = "https://next.example.test" });

        await using var provider = await context.CreateServiceProviderAsync();
        provider.GetRequiredService<IDataverseConnectionPool>();

        // The source is what the pool connects with, so this is where a tool writes.
        var source = received.Should().ContainSingle().Which.Should().ContainSingle().Which
            .Should().BeOfType<ProfileConnectionSourceAdapter>().Which.Source;
        source.EnvironmentUrl.Should().Be(expected);
        source.Profile.Username.Should().Be("original@invalid.test");
        provider.GetRequiredService<ResolvedConnectionInfo>().EnvironmentUrl.Should().Be(expected);
        provider.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl.Should().Be(expected);
        source.Dispose();
    }

    [Fact]
    public async Task SameEnvironmentIsAllowed_UnknownSwitchRejected_AndOptionsAreCopied()
    {
        using var fixture = new Fixture();
        await fixture.SaveAsync();
        var options = new McpSessionOptions();
        using var context = fixture.Context(options);
        options.AllowedEnvironments.Add("https://next.example.test");
        await context.InitializeAsync();
        await context.SwitchEnvironmentAsync(new() { Url = "HTTPS://INITIAL.EXAMPLE.TEST/" });
        var act = () => context.SwitchEnvironmentAsync(new() { Url = "https://next.example.test" });
        await act.Should().ThrowAsync<PpdsException>().WithMessage("*may not switch*without --allowed-env*");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-session-" + Guid.NewGuid().ToString("N"));
        public ProfileStore Store { get; }
        public AuthProfile Profile { get; } = new() { Index = 1, Name = "fixture", Username = "original@invalid.test", Environment = new() { Url = "https://initial.example.test" } };
        public ProfileCollection Collection { get; }
        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            Store = new(Path.Combine(_directory, "profiles.json"));
            Collection = new() { Profiles = [Profile], ActiveProfileIndex = 1 };
        }
        public Task SaveAsync() => Store.SaveAsync(Collection);
        public McpToolContext Context(McpSessionOptions? options = null) => new(Store, Mock.Of<ISecureCredentialStore>(), options ?? new());
        public void Dispose()
        {
            Store.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }
}
