using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Auth.Credentials;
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

    // ---- changes the user confirmed in the TUI's profile dialog, and what a delete cleans up ----------------------------

    private static readonly DateTimeOffset Created = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private string ConfigPath => Path.Combine(_dir, "environments.json");

    private static AuthProfile Dev(string applicationId = "app-1", DateTimeOffset? createdAt = null) => new()
    {
        Name = "dev",
        AuthMethod = AuthMethod.ClientSecret,
        ApplicationId = applicationId,
        TenantId = "tenant",
        CreatedAt = createdAt ?? Created,
        Environment = EnvironmentInfo.Create(DevUrl, "Dev"),
    };

    /// <summary>Seeds "keeper" (index 1, active), "dev" (index 2) and the given profiles, and a configuration for the Dev URL.</summary>
    private async Task SeedDevAsync(params AuthProfile[] others)
    {
        using var seed = new ProfileStore(_path);
        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "keeper", CreatedAt = Created }, setAsActive: true);
        collection.Add(Dev());
        foreach (var other in others)
            collection.Add(other);
        await seed.SaveAsync(collection);

        using var configs = new EnvironmentConfigStore(ConfigPath);
        await configs.SaveConfigAsync(DevUrl, label: "DEV");
    }

    private static ProfileService ServiceWithFakes(
        ProfileStore store, Mock<ISecureCredentialStore> credentials, EnvironmentConfigStore? configs = null)
        => new(store, NullLogger<ProfileService>.Instance, () => credentials.Object, configs);

    /// <summary>The content the profiles file would have after another process made <paramref name="edit"/>.</summary>
    private async Task<byte[]> ContentAfterAsync(Action<ProfileCollection> edit)
    {
        var copy = Path.Combine(_dir, "other-process.json");
        File.Copy(_path, copy, overwrite: true);
        using (var other = new ProfileStore(copy))
        {
            var collection = await other.LoadAsync();
            edit(collection);
            await other.SaveAsync(collection);
        }

        return await File.ReadAllBytesAsync(copy);
    }

    /// <summary>
    /// Starts <paramref name="change"/> while this test holds the profiles lock. Everything before the lock runs
    /// synchronously, so the change has then read the profiles and waits to save them. The file gets
    /// <paramref name="content"/> in between, as another process would have saved it.
    /// </summary>
    private async Task ReplaceFileBeforeTheSaveAsync(Func<Task> change, byte[] content)
    {
        Task running;
        using (new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            running = change();
            running.IsCompleted.Should().BeFalse("the change waits for the profiles lock");
            await File.WriteAllBytesAsync(_path, content);
        }

        await running;
    }

    private static void ReplaceDev(ProfileCollection collection, AuthProfile replacement)
    {
        replacement.Index = collection.GetByName("dev")!.Index;
        collection.RemoveByName("dev").Should().BeTrue();
        collection.Add(replacement);
    }

    /// <summary>
    /// The profile changes while its delete or rename confirmation is open. Except after a rename or a delete, the list
    /// still shows the same index and name for it.
    /// </summary>
    [Theory]
    [InlineData(true, "another account")]
    [InlineData(true, "created again")]
    [InlineData(true, "account id recorded")]
    [InlineData(true, "renamed")]
    [InlineData(true, "deleted")]
    [InlineData(false, "another account")]
    [InlineData(false, "created again")]
    [InlineData(false, "account id recorded")]
    [InlineData(false, "renamed")]
    [InlineData(false, "deleted")]
    public async Task AConfirmedChange_OfAProfileThatChangedMeanwhile_IsRefused_RefreshesTheList_AndTouchesNothing(
        bool delete, string change)
    {
        await SeedDevAsync();
        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var credentials = new Mock<ISecureCredentialStore>();
        var service = ServiceWithFakes(store, credentials, configs);
        var shown = (await service.GetProfilesAsync()).Single(p => p.Name == "dev");

        Action<ProfileCollection> edit = change switch
        {
            "another account" => c => ReplaceDev(c, Dev("app-2")),
            "created again" => c => ReplaceDev(c, Dev(createdAt: Created.AddDays(1))),
            "account id recorded" => c => c.GetByName("dev")!.HomeAccountId = "oid.tid",
            "renamed" => c => c.GetByName("dev")!.Name = "production",
            "deleted" => c => c.RemoveByName("dev"),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var content = await ContentAfterAsync(edit);
        await File.WriteAllBytesAsync(_path, content);
        var configContent = await File.ReadAllBytesAsync(ConfigPath);

        var refreshes = 0;
        var refused = (await FluentActions.Awaiting(() => PPDS.Cli.Tui.Dialogs.ProfileSelectorDialog.ChangeConfirmedAsync(
            service,
            s => delete ? s.DeleteProfileAsync(shown) : s.RenameProfileAsync(shown, "new-name"),
            () =>
            {
                refreshes++;
                return Task.CompletedTask;
            })).Should().ThrowAsync<PpdsException>()).Which;

        refused.ErrorCode.Should().Be(ErrorCodes.Profile.ChangedElsewhere);
        refused.UserMessage.Should().Contain("[2] dev").And.NotContain("app-").And.NotContain("oid.tid");
        refreshes.Should().Be(1);
        (await File.ReadAllBytesAsync(_path)).Should().Equal(content);
        (await File.ReadAllBytesAsync(ConfigPath)).Should().Equal(configContent);
        credentials.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The profile is replaced, renamed or gets another cached account after the service checked it and before it saves.
    /// The store refuses the save, so the cleanup of a delete never starts.
    /// </summary>
    [Theory]
    [InlineData(true, "another account")]
    [InlineData(true, "renamed")]
    [InlineData(true, "account id changed")]
    [InlineData(true, "account id recorded")]
    [InlineData(true, "puid changed")]
    [InlineData(true, "puid recorded")]
    [InlineData(false, "another account")]
    [InlineData(false, "renamed")]
    [InlineData(false, "account id changed")]
    [InlineData(false, "account id recorded")]
    [InlineData(false, "puid changed")]
    [InlineData(false, "puid recorded")]
    public async Task AConfirmedChange_OfAProfileReplacedJustBeforeTheSave_IsRefused_AndTouchesNothing(
        bool delete, string change)
    {
        await SeedDevAsync();
        Action<ProfileCollection> edit = change switch
        {
            "another account" => c => ReplaceDev(c, Dev("app-2")),
            "renamed" => c => c.GetByName("dev")!.Name = "production",
            "account id changed" or "account id recorded" => c => c.GetByName("dev")!.HomeAccountId = "oid-2.tid-2",
            "puid changed" or "puid recorded" => c => c.GetByName("dev")!.Puid = "puid-2",
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        if (change.EndsWith("changed", StringComparison.Ordinal))
        {
            await File.WriteAllBytesAsync(_path, await ContentAfterAsync(c =>
            {
                c.GetByName("dev")!.HomeAccountId = "oid-1.tid-1";
                c.GetByName("dev")!.Puid = "puid-1";
            }));
        }

        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var credentials = new Mock<ISecureCredentialStore>();
        var service = ServiceWithFakes(store, credentials, configs);
        var shown = (await service.GetProfilesAsync()).Single(p => p.Name == "dev");
        var content = await ContentAfterAsync(edit);
        var configContent = await File.ReadAllBytesAsync(ConfigPath);

        var refreshes = 0;
        await FluentActions.Awaiting(() => ReplaceFileBeforeTheSaveAsync(
            () => PPDS.Cli.Tui.Dialogs.ProfileSelectorDialog.ChangeConfirmedAsync(
                service,
                s => delete ? s.DeleteProfileAsync(shown) : s.RenameProfileAsync(shown, "new-name"),
                () =>
                {
                    refreshes++;
                    return Task.CompletedTask;
                }),
            content)).Should().ThrowAsync<ProfileConflictException>();

        refreshes.Should().Be(1);
        (await File.ReadAllBytesAsync(_path)).Should().Equal(content);
        (await File.ReadAllBytesAsync(ConfigPath)).Should().Equal(configContent);
        credentials.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Another profile in the file gets the index of the confirmed one, either before the service reads the file or just
    /// before it saves. The profile cannot be told apart, so the change is refused and the cleanup never starts.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AConfirmedChange_OfAProfileWhoseIndexIsRepeated_IsRefused_AndTouchesNothing(
        bool delete, bool justBeforeTheSave)
    {
        await SeedDevAsync(new AuthProfile { Name = "third", CreatedAt = Created });
        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var credentials = new Mock<ISecureCredentialStore>();
        var service = ServiceWithFakes(store, credentials, configs);
        var confirmed = (IConfirmedProfileService)service;
        var shown = (await service.GetProfilesAsync()).Single(p => p.Name == "dev");

        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(_path))!;
        json["profiles"]![2]!["index"] = shown.Index;
        var content = System.Text.Encoding.UTF8.GetBytes(json.ToJsonString());
        var configContent = await File.ReadAllBytesAsync(ConfigPath);

        Func<Task> change = () => delete
            ? confirmed.DeleteProfileAsync(shown)
            : confirmed.RenameProfileAsync(shown, "new-name");
        if (justBeforeTheSave)
        {
            await FluentActions.Awaiting(() => ReplaceFileBeforeTheSaveAsync(change, content))
                .Should().ThrowAsync<ProfilesFileException>();
        }
        else
        {
            await File.WriteAllBytesAsync(_path, content);
            await FluentActions.Awaiting(change).Should().ThrowAsync<ProfilesFileException>();
        }

        (await File.ReadAllBytesAsync(_path)).Should().Equal(content);
        (await File.ReadAllBytesAsync(ConfigPath)).Should().Equal(configContent);
        credentials.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The active profile is recorded by name only and renamed, from the profile list or by name as <c>ppds auth update</c>
    /// does. It stays active and is reported as active.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenameOfTheActiveProfile_RecordedByNameOnly_KeepsItActive(bool confirmedChange)
    {
        await SeedDevAsync();
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(_path))!.AsObject();
        json.Remove("activeProfileIndex").Should().BeTrue();
        await File.WriteAllTextAsync(_path, json.ToJsonString());
        using var store = new ProfileStore(_path);
        var service = ServiceWithFakes(store, new Mock<ISecureCredentialStore>());

        ProfileSummary renamed;
        if (confirmedChange)
        {
            var shown = (await service.GetProfilesAsync()).Single(p => p.Name == "keeper");
            renamed = await ((IConfirmedProfileService)service).RenameProfileAsync(shown, "renamed");
        }
        else
        {
            renamed = await service.UpdateProfileAsync("keeper", newName: "renamed");
        }

        renamed.IsActive.Should().BeTrue();
        FileState().ActiveProfile!.Name.Should().Be("renamed");
    }

    /// <summary>The ordinary case. A selection made elsewhere while the confirmation is open does not change the profile.</summary>
    [Fact]
    public async Task AConfirmedRenameAndDelete_OfTheProfileShown_AreMade()
    {
        await SeedDevAsync(new AuthProfile { Name = "third", CreatedAt = Created });
        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var credentials = new Mock<ISecureCredentialStore>();
        var service = ServiceWithFakes(store, credentials, configs);
        var confirmed = (IConfirmedProfileService)service;
        var shown = (await service.GetProfilesAsync()).Single(p => p.Name == "dev");
        using (var cliStore = new ProfileStore(_path))
            await Service(cliStore).SetActiveProfileAsync("third");

        var renamed = await confirmed.RenameProfileAsync(shown, "renamed");

        renamed.DisplayIdentifier.Should().Be("[2] renamed");
        FileState().GetByIndex(2)!.Name.Should().Be("renamed");
        credentials.VerifyNoOtherCalls();

        var refreshes = 0;
        await PPDS.Cli.Tui.Dialogs.ProfileSelectorDialog.ChangeConfirmedAsync(
            service,
            s => s.DeleteProfileAsync(renamed),
            () =>
            {
                refreshes++;
                return Task.CompletedTask;
            });

        refreshes.Should().Be(0);
        var file = FileState();
        file.GetByIndex(2).Should().BeNull();
        file.ActiveProfile!.Name.Should().Be("third");
        credentials.Verify(c => c.RemoveAsync("app-1", It.IsAny<CancellationToken>()), Times.Once);
        (await configs.GetConfigAsync(DevUrl)).Should().BeNull("no saved profile uses the environment any more");
    }

    /// <summary>A service that cannot check the profile is never asked to change whatever has its name now.</summary>
    [Fact]
    public async Task AConfirmedChange_WithAServiceThatCannotCheckTheProfile_IsRefused()
    {
        var service = new Mock<IProfileService>();
        var called = false;

        await FluentActions.Awaiting(() => PPDS.Cli.Tui.Dialogs.ProfileSelectorDialog.ChangeConfirmedAsync(
            service.Object,
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            },
            () => Task.CompletedTask)).Should().ThrowAsync<PpdsException>();

        called.Should().BeFalse();
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AProfileSummary_DoesNotSerializeOrPrintItsFingerprintOrAccountFields()
    {
        var profile = Dev();
        profile.Username = "user@contoso.com";
        profile.ObjectId = "object-id";
        profile.HomeAccountId = "home-account-id";
        profile.Puid = "puid-value";
        await SeedDevAsync();
        await File.WriteAllBytesAsync(_path, await ContentAfterAsync(c => ReplaceDev(c, profile)));
        using var store = new ProfileStore(_path);

        var shown = (await Service(store).GetProfilesAsync()).Single(p => p.Name == "dev");

        shown.ProfileFingerprint.Should().NotBeNullOrEmpty();
        foreach (var text in new[] { System.Text.Json.JsonSerializer.Serialize(shown), shown.ToString() })
        {
            text.Should().Contain("user@contoso.com")
                .And.NotContain("Fingerprint").And.NotContain(shown.ProfileFingerprint!)
                .And.NotContain("object-id").And.NotContain("home-account-id").And.NotContain("puid-value");
        }
    }

    /// <summary>The profiles the deleting process had read show no other use of the environment, but the saved ones do.</summary>
    [Fact]
    public async Task Delete_KeepsTheEnvironmentConfig_WhenAProfileSavedMeanwhileUsesIt()
    {
        await SeedDevAsync();
        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var service = ServiceWithFakes(store, new Mock<ISecureCredentialStore>(), configs);
        var content = await ContentAfterAsync(c => c.Add(new AuthProfile
        {
            Name = "created-elsewhere",
            CreatedAt = Created,
            Environment = EnvironmentInfo.Create(DevUrl.ToUpperInvariant() + "/", "Dev"),
        }));

        await ReplaceFileBeforeTheSaveAsync(() => service.DeleteProfileAsync("dev"), content);

        FileState().All.Select(p => p.Name).Should().Equal("keeper", "created-elsewhere");
        (await configs.GetConfigAsync(DevUrl)).Should().NotBeNull();
    }

    /// <summary>The profiles the deleting process had read still show another use of the environment, but the saved ones do not.</summary>
    [Fact]
    public async Task Delete_RemovesTheEnvironmentConfig_WhenNoSavedProfileUsesItAnyMore()
    {
        await SeedDevAsync(new AuthProfile
        {
            Name = "moved-elsewhere",
            CreatedAt = Created,
            Environment = EnvironmentInfo.Create(DevUrl, "Dev"),
        });
        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var service = ServiceWithFakes(store, new Mock<ISecureCredentialStore>(), configs);
        var content = await ContentAfterAsync(
            c => c.GetByName("moved-elsewhere")!.Environment = EnvironmentInfo.Create(ProdUrl, "Prod"));

        await ReplaceFileBeforeTheSaveAsync(() => service.DeleteProfileAsync("dev"), content);

        FileState().GetByName("moved-elsewhere")!.Environment!.Url.Should().Be(ProdUrl);
        (await configs.GetConfigAsync(DevUrl)).Should().BeNull();
    }

    /// <summary>When the saved profiles cannot be read after a delete, nothing shows what is still in use, so it all stays.</summary>
    [Fact]
    public async Task TheCleanupOfADelete_KeepsTheSecretAndTheEnvironmentConfig_WhenTheSavedProfilesCannotBeRead()
    {
        await SeedDevAsync();
        using var store = new ProfileStore(_path);
        using var configs = new EnvironmentConfigStore(ConfigPath);
        var credentials = new Mock<ISecureCredentialStore>();
        var service = ServiceWithFakes(store, credentials, configs);
        await File.WriteAllTextAsync(_path, "{ \"version\": 2, \"profiles\": [");

        await service.CleanUpDeletedProfileAsync(Dev(), CancellationToken.None);

        credentials.VerifyNoOtherCalls();
        (await configs.GetConfigAsync(DevUrl)).Should().NotBeNull();
    }

    /// <summary>
    /// Clearing all profiles with an unreadable file stops before it removes anything (#2001). The token cache here is a
    /// placeholder file in the test's own folder, and the credential store is a fake.
    /// </summary>
    [Theory]
    [InlineData("{ \"version\": 2, \"profiles\": [ { \"index\": 1, ")]
    [InlineData("""{"version":1,"profiles":{"http":{"commandName":"Project"}}}""")]
    [InlineData("""{"version":1,"profiles":{"1":{"index":"bad"}}}""")]
    [InlineData("""{"version":2,"profiles":[{"commandName":"Project"}]}""")]
    [InlineData("""{"version":1,"profiles":{"1":{"index":1,"name":{"first":"one"}}}}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"applicationId":"app-1","applicationId":"app-2"}]}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"name":"\uD800"}]}""")]
    public Task ClearAll_WithAnUnreadableProfilesFile_KeepsTheFile_AndTouchesNoTokenOrSecret(string profiles)
        => ClearAllIsRefusedAsync(System.Text.Encoding.UTF8.GetBytes(profiles));

    /// <summary>The same for a file that would be v1 or v2 but for one byte (in place of the question mark) that is not UTF-8.</summary>
    [Theory]
    [InlineData("""{"version":1,"profiles":{"1":{"index":1,"name":"on?"}}}""")]
    [InlineData("""{"version":2,"profiles":[{"index":1,"name":"on?"}]}""")]
    public Task ClearAll_WithAProfilesFileThatIsNotValidText_KeepsTheFile_AndTouchesNoTokenOrSecret(string profiles)
        => ClearAllIsRefusedAsync(System.Text.Encoding.Latin1.GetBytes(profiles.Replace('?', 'ÿ')));

    private async Task ClearAllIsRefusedAsync(byte[] content)
    {
        await File.WriteAllBytesAsync(_path, content);
        var tokenCache = Path.Combine(_dir, ProfilePaths.TokenCacheFileName);
        await File.WriteAllTextAsync(tokenCache, "placeholder");
        using var store = new ProfileStore(_path);
        var credentials = new Mock<ISecureCredentialStore>();

        await FluentActions.Awaiting(() => ServiceWithFakes(store, credentials).ClearAllAsync())
            .Should().ThrowAsync<ProfilesFileException>();

        (await File.ReadAllBytesAsync(_path)).Should().Equal(content);
        (await File.ReadAllTextAsync(tokenCache)).Should().Be("placeholder");
        credentials.VerifyNoOtherCalls();
        Directory.GetFiles(_dir).Should().BeEquivalentTo(new[] { _path, _path + ".lock", tokenCache });
    }
}
