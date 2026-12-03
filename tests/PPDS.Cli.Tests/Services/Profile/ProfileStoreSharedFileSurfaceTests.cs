using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Profile;
using Xunit;
using EnvironmentInfo = PPDS.Auth.Profiles.EnvironmentInfo;

namespace PPDS.Cli.Tests.Services.Profile;

/// <summary>
/// The long-lived surfaces hold one <see cref="ProfileStore"/> for their lifetime: the daemon's RPC handler and the
/// TUI's profile service. A selection the CLI (another store on the same file) makes is seen by them without a
/// restart, and their own later saves keep it (#1828). An unreadable profiles file is reported with its code and a
/// message naming the file on the CLI and in the daemon (#2001). Every test works in its own temporary folder.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProfileStoreSharedFileSurfaceTests : IDisposable
{
    private const string DevUrl = "https://dev.crm.dynamics.com";
    private const string ProdUrl = "https://prod.crm.dynamics.com";

    private readonly string _dir;
    private readonly string _path;

    public ProfileStoreSharedFileSurfaceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ppds-profiles-cli-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "profiles.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private async Task SeedAsync()
    {
        using var seed = new ProfileStore(_path);
        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "one", Environment = EnvironmentInfo.Create(DevUrl, "Dev") });
        collection.Add(new AuthProfile { Name = "two" });
        await seed.SaveAsync(collection);
    }

    private ProfileCollection FileState()
    {
        using var fresh = new ProfileStore(_path);
        return fresh.Load();
    }

    private static ProfileService Service(ProfileStore store) => new(store, NullLogger<ProfileService>.Instance);

    [Fact]
    public async Task TheDaemon_SeesTheClisAuthSelect_WithoutARestart_AndItsOwnSelectKeepsTheClisEnvSelect()
    {
        await SeedAsync();
        using var daemonStore = new ProfileStore(_path);
        using var services = new ServiceCollection().AddSingleton(daemonStore).BuildServiceProvider();
        var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, services);
        (await handler.AuthListAsync(CancellationToken.None)).ActiveProfile.Should().Be("one");

        // The CLI, another process: auth select.
        using (var cliStore = new ProfileStore(_path))
            await Service(cliStore).SetActiveProfileAsync("two");

        (await handler.AuthListAsync(CancellationToken.None)).ActiveProfile.Should().Be("two", "the daemon sees it without a restart");
        (await handler.AuthWhoAsync(CancellationToken.None)).Name.Should().Be("two");

        // The CLI: env select on profile one. Then the daemon selects profile one; the CLI's environment stays.
        using (var cliStore = new ProfileStore(_path))
            await Service(cliStore).SetEnvironmentAsync("one", ProdUrl, "Prod");

        await handler.AuthSelectAsync(name: "one", cancellationToken: CancellationToken.None);

        var file = FileState();
        file.ActiveProfile!.Name.Should().Be("one");
        file.GetByName("one")!.Environment!.Url.Should().Be(ProdUrl);
    }

    [Fact]
    public async Task TheTui_SeesTheClisSelection_WithoutARestart_AndItsOwnSaveKeepsIt()
    {
        await SeedAsync();
        using var tuiStore = new ProfileStore(_path);
        var tui = Service(tuiStore);
        (await tui.GetActiveProfileAsync())!.Name.Should().Be("one");

        using (var cliStore = new ProfileStore(_path))
            await Service(cliStore).SetActiveProfileAsync("two");

        (await tui.GetActiveProfileAsync())!.Name.Should().Be("two");

        // The TUI saves an environment for profile one; the CLI's auth select stays.
        await tui.SetEnvironmentAsync("one", ProdUrl, "Prod");

        var file = FileState();
        file.ActiveProfile!.Name.Should().Be("two");
        file.GetByName("one")!.Environment!.Url.Should().Be(ProdUrl);
    }

    [Fact]
    public async Task AnUnreadableProfilesFile_IsReportedWithItsCode_OnTheCli_AndInTheDaemon_AndKept()
    {
        const string broken = "{ \"version\": 2, \"profiles\": [ { \"index\": 1, ";
        await File.WriteAllTextAsync(_path, broken);
        using var store = new ProfileStore(_path);

        // CLI
        var failure = (await FluentActions.Awaiting(() => Service(store).GetProfilesAsync())
            .Should().ThrowAsync<ProfilesFileException>()).Which;
        var (error, exitCode) = ExceptionMapper.MapWithExitCode(failure);
        error.Code.Should().Be(ErrorCodes.Validation.ProfilesFileInvalid).And.Be("Validation.ProfilesFileInvalid");
        exitCode.Should().Be(ExitCodes.InvalidArguments);
        error.Message.Should().Contain(Path.GetFullPath(_path)).And.Contain("has not changed or deleted it");

        // Daemon: passed on with its code and message, not redacted to an internal error.
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, services);
        var rpc = (await FluentActions.Awaiting(() => handler.SafeExecuteAsync<int>("auth/list", async () =>
        {
            await store.LoadAsync();
            return 0;
        })).Should().ThrowAsync<RpcException>()).Which;
        rpc.StructuredErrorCode.Should().Be(ErrorCodes.Validation.ProfilesFileInvalid);
        rpc.Message.Should().Contain(Path.GetFullPath(_path));

        (await File.ReadAllTextAsync(_path)).Should().Be(broken);
    }
}
