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

    /// <summary>
    /// An unreadable file through <see cref="ExceptionMapper"/> (the CLI commands that map their errors, such as
    /// <c>solutions list</c>; <c>ppds auth</c> and <c>ppds env list/select/who</c> print the message and exit 2) and
    /// through a daemon method that runs inside <c>SafeExecuteAsync</c>.
    /// </summary>
    [Fact]
    public async Task AnUnreadableProfilesFile_IsReportedWithItsCode_ByTheCliMapper_AndBySafeExecute_AndKept()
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

        // A daemon method run inside SafeExecuteAsync: passed on with its code and message, not redacted.
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, services);
        var rpc = (await FluentActions.Awaiting(() => handler.SafeExecuteAsync<int>("any/method", async () =>
        {
            await store.LoadAsync();
            return 0;
        })).Should().ThrowAsync<RpcException>()).Which;
        rpc.StructuredErrorCode.Should().Be(ErrorCodes.Validation.ProfilesFileInvalid);
        rpc.Message.Should().Contain(Path.GetFullPath(_path));

        (await File.ReadAllTextAsync(_path)).Should().Be(broken);
    }

    /// <summary>
    /// Every daemon method that reads the profiles file reports an unreadable file with its code and message, and leaves
    /// it in place: those that call the store directly, the <c>profiles/*</c> methods through the profile service (the
    /// store is read before any sign-in), and one that reads it inside the daemon's error wrapper (<c>env/who</c>).
    /// </summary>
    [Theory]
    [InlineData("auth/list")]
    [InlineData("auth/who")]
    [InlineData("auth/select")]
    [InlineData("env/list")]
    [InlineData("env/select")]
    [InlineData("env/who")]
    [InlineData("profiles/create")]
    [InlineData("profiles/delete")]
    [InlineData("profiles/rename")]
    [InlineData("query/history/list")]
    [InlineData("query/history/delete")]
    public async Task AnUnreadableProfilesFile_IsReportedWithItsCode_ByEachDaemonMethodThatReadsIt(string method)
    {
        const string broken = "{ \"version\": 2, \"profiles\": [ { \"index\": 1, ";
        await File.WriteAllTextAsync(_path, broken);
        using var store = new ProfileStore(_path);
        using var services = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton<IProfileService>(Service(store))
            .BuildServiceProvider();
        var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, services);
        var ct = CancellationToken.None;

        Func<Task> call = method switch
        {
            "auth/list" => () => handler.AuthListAsync(ct),
            "auth/who" => () => handler.AuthWhoAsync(ct),
            "auth/select" => () => handler.AuthSelectAsync(name: "one", cancellationToken: ct),
            "env/list" => () => handler.EnvListAsync(cancellationToken: ct),
            "env/select" => () => handler.EnvSelectAsync("dev", ct),
            "env/who" => () => handler.EnvWhoAsync(ct),
            "profiles/create" => () => handler.ProfilesCreateAsync("DeviceCode", name: "new", cancellationToken: ct),
            "profiles/delete" => () => handler.ProfilesDeleteAsync(name: "one", cancellationToken: ct),
            "profiles/rename" => () => handler.ProfilesRenameAsync("one", "uno", ct),
            "query/history/list" => () => handler.QueryHistoryListAsync(new QueryHistoryListRequest { Limit = 10 }, ct),
            "query/history/delete" => () => handler.QueryHistoryDeleteAsync(new QueryHistoryDeleteRequest { Id = "entry" }, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };

        var rpc = (await FluentActions.Awaiting(call).Should().ThrowAsync<RpcException>()).Which;
        rpc.StructuredErrorCode.Should().Be(ErrorCodes.Validation.ProfilesFileInvalid);
        rpc.Message.Should().Contain(Path.GetFullPath(_path));
        (await File.ReadAllTextAsync(_path)).Should().Be(broken);
    }

    /// <summary>
    /// <c>ppds env config</c> reports an unreadable profiles file as one line with its exit code (3), not as
    /// System.CommandLine's "Unhandled exception" with exit 1.
    /// </summary>
    [Fact]
    public async Task EnvConfig_ReportsAnUnreadableProfilesFile_WithItsExitCode()
    {
        await File.WriteAllTextAsync(_path, "{ \"version\": 2, \"profiles\": [");
        using var store = new ProfileStore(_path);

        var exitCode = await PPDS.Cli.Commands.Env.EnvCommandGroup.ReportingFailuresAsync(async () =>
        {
            await store.LoadAsync();
            return 0;
        });

        exitCode.Should().Be(ExitCodes.InvalidArguments);
    }

    /// <summary>A save refused because another process deleted the profile: exit 2 with its own code through the CLI mapper, and passed on by the daemon.</summary>
    [Fact]
    public async Task ARefusedSave_IsReportedWithItsCode_OnTheCliAndInTheDaemon()
    {
        await SeedAsync();
        using var stale = new ProfileStore(_path);
        var staleCollection = await stale.LoadAsync();
        using (var other = new ProfileStore(_path))
        {
            var collection = await other.LoadAsync();
            collection.RemoveByName("two");
            await other.SaveAsync(collection);
        }

        staleCollection.GetByName("two")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod");
        var conflict = (await FluentActions.Awaiting(() => stale.SaveAsync(staleCollection))
            .Should().ThrowAsync<ProfileConflictException>()).Which;

        var (error, exitCode) = ExceptionMapper.MapWithExitCode(conflict);
        error.Code.Should().Be(ErrorCodes.Profile.ChangedElsewhere).And.Be("Profile.ChangedElsewhere");
        exitCode.Should().Be(ExitCodes.Failure);
        error.Message.Should().Contain("Run the command again");

        using var services = new ServiceCollection().AddSingleton(stale).BuildServiceProvider();
        var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, services);
        var rpc = (await FluentActions.Awaiting(() => handler.SafeExecuteAsync<int>("any/method", () => throw conflict))
            .Should().ThrowAsync<RpcException>()).Which;
        rpc.StructuredErrorCode.Should().Be(ErrorCodes.Profile.ChangedElsewhere);
    }

    /// <summary>
    /// The profiles lock held by another command past the time-out: reported as <c>Profile.Locked</c> with exit 2, not as
    /// a connection time-out (exit 4), on the CLI and in the daemon.
    /// </summary>
    [Fact]
    public async Task ALockTimeOut_IsReportedAsProfileLocked_NotAsAConnectionError()
    {
        await SeedAsync();
        using var store = new ProfileStore(_path);
        typeof(ProfileStore).GetProperty("LockTimeout", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(store, TimeSpan.FromMilliseconds(200));
        var collection = await store.LoadAsync();
        collection.SetActiveByName("two");

        ProfileStoreLockException locked;
        using (new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            locked = (await FluentActions.Awaiting(() => store.SaveAsync(collection))
                .Should().ThrowAsync<ProfileStoreLockException>()).Which;
        }

        var (error, exitCode) = ExceptionMapper.MapWithExitCode(locked);
        error.Code.Should().Be(ErrorCodes.Profile.Locked).And.Be("Profile.Locked");
        exitCode.Should().Be(ExitCodes.Failure);
        error.Message.Should().Contain("another PPDS command");

        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var handler = new RpcMethodHandler(new Mock<IDaemonConnectionPoolManager>().Object, services);
        var rpc = (await FluentActions.Awaiting(() => handler.SafeExecuteAsync<int>("any/method", () => throw locked))
            .Should().ThrowAsync<RpcException>()).Which;
        rpc.StructuredErrorCode.Should().Be(ErrorCodes.Profile.Locked);
    }
}
