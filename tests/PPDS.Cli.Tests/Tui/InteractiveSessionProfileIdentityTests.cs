using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Screens;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Cli.Tests.Tui;

/// <summary>
/// Issue #1825: the TUI cached service providers by profile name, so a profile deleted and re-created under the same
/// name for another account kept the old account's connection pool. Providers are now cached by the profile's sign-in
/// identity, and a tab is bound to the identity of its first connection. The counting factory records every provider
/// built; the session's profile store stands for the profile file as this TUI's profile dialogs change it.
/// </summary>
/// <remarks>
/// The tab's profile "dev" is never the active profile here: a successful query saves history through the active
/// profile in the background, and counting only the providers built for a named profile keeps that out of the counts.
/// </remarks>
[Trait("Category", "TuiUnit")]
public sealed class InteractiveSessionProfileIdentityTests : IDisposable
{
    private const string Url = "https://dev.crm.dynamics.com";
    private const string TargetUrl = "https://target.crm.dynamics.com";

    private readonly TempProfileStore _profiles;
    private readonly EnvironmentConfigStore _envStore;
    private readonly MockServiceProviderFactory _factory;
    private readonly InteractiveSession _session;

    public InteractiveSessionProfileIdentityTests()
    {
        _profiles = new TempProfileStore();
        _envStore = new EnvironmentConfigStore(Path.Combine(_profiles.TempDirectory, "environments.json"));
        _factory = new MockServiceProviderFactory();
        _session = NewSession(_factory);
    }

    public void Dispose()
    {
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _envStore.Dispose();
        _profiles.Dispose();
    }

    private InteractiveSession NewSession(MockServiceProviderFactory factory) =>
        new(null, _profiles.Store, _envStore, new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);

    /// <summary>Providers built for a named profile (the background history save uses the active profile, unnamed).</summary>
    private int NamedCreations => _factory.CreationLog.Count(c => c.ProfileName != null);

    private static AuthProfile Account(string name, string user)
    {
        var profile = TempProfileStore.CreateTestProfile(name, environmentUrl: Url, environmentName: "Dev");
        profile.Username = user;
        profile.ObjectId = user.Split('@')[0] + "-oid";
        return profile;
    }

    /// <summary>The HomeAccountId MSAL records for an account: its ObjectId, a dot and its tenant id.</summary>
    private static string HomeId(string objectId) => objectId + ".tenant-id";

    private async Task RecordHomeAccountIdAsync(string profileName, string homeAccountId)
    {
        // A sign-in (another process, or the TUI's own factory callback, which uses a store of its own).
        using var signIn = new ProfileStore(_profiles.Store.FilePath);
        var collection = await signIn.LoadAsync();
        collection.GetByName(profileName)!.HomeAccountId = homeAccountId;
        await signIn.SaveAsync(collection);
    }

    /// <summary>"other" (Carol) is active and first; "dev" (Alice) is the profile under test.</summary>
    private Task SeedAsync() =>
        _profiles.SeedProfilesAsync("other", Account("other", "carol@contoso.com"), Account("dev", "alice@contoso.com"));

    /// <summary>Deletes the profile and creates another with the same name, as the profile dialogs do.</summary>
    private async Task DeleteAndRecreateAsync(string name, string newUser)
    {
        var collection = await _profiles.Store.LoadAsync();
        Assert.True(collection.RemoveByName(name));
        collection.Add(Account(name, newUser));
        await _profiles.Store.SaveAsync(collection);
    }

    private async Task DeleteAsync(string name)
    {
        var collection = await _profiles.Store.LoadAsync();
        Assert.True(collection.RemoveByName(name));
        await _profiles.Store.SaveAsync(collection);
    }

    private static async Task<string?> RunQueryAsync(SqlQueryPresenter presenter)
    {
        string? error = null;
        void OnError(string message) => error = message;
        presenter.ErrorOccurred += OnError;
        try
        {
            await presenter.ExecuteAsync("SELECT accountid FROM account", CancellationToken.None);
        }
        finally
        {
            presenter.ErrorOccurred -= OnError;
        }

        return error;
    }

    [Fact]
    public async Task DeleteThenRecreateSameName_WithAnotherAccount_BuildsANewProvider()
    {
        await SeedAsync();
        var first = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        await DeleteAndRecreateAsync("dev", "bob@contoso.com");
        var next = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        Assert.NotSame(first, next);
        Assert.Equal(2, NamedCreations);
    }

    [Fact]
    public async Task SameProfile_RequestedAgainByNameOrAsTheDefault_ReusesItsProvider()
    {
        await _profiles.SeedProfilesAsync("dev", Account("dev", "alice@contoso.com"));

        var first = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);
        var again = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);
        var asDefault = await _session.GetServiceProviderAsync(Url);

        Assert.Same(first, again);
        Assert.Same(first, asDefault);
        Assert.Single(_factory.CreationLog);
    }

    [Fact]
    public async Task ReleasingRemovedProfiles_DisposesOnlyTheDeletedAccountsProviders()
    {
        await SeedAsync();
        var deletedAccounts = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);
        var otherAccounts = await _session.GetServiceProviderAsync(Url, "other", CancellationToken.None);

        await DeleteAndRecreateAsync("dev", "bob@contoso.com");
        await _session.ReleaseProvidersOfRemovedProfilesAsync();

        // Anything still holding the deleted account's provider fails; it is not rebuilt behind its back.
        Assert.Throws<ObjectDisposedException>(() => deletedAccounts.GetService<ISqlQueryService>());
        Assert.NotNull(otherAccounts.GetService<ISqlQueryService>());
        Assert.Same(otherAccounts, await _session.GetServiceProviderAsync(Url, "other", CancellationToken.None));
        Assert.Equal(2, NamedCreations);
    }

    [Fact]
    public async Task TabBoundToADeletedProfile_ThatWasRecreated_SaysSo_AndBuildsNothingForTheNewAccount()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));

        await DeleteAndRecreateAsync("dev", "bob@contoso.com");
        var error = await RunQueryAsync(presenter);

        Assert.NotNull(error);
        Assert.Contains("'dev' was deleted, replaced, or its sign-in details changed", error);
        Assert.Equal(1, NamedCreations);

        // Loading another page of the earlier result is refused the same way.
        string? pageError = null;
        presenter.ErrorOccurred += message => pageError = message;
        await presenter.LoadMoreAsync(CancellationToken.None);
        Assert.NotNull(pageError);
        Assert.Contains("deleted, replaced, or its sign-in details changed", pageError);
        Assert.Equal(1, NamedCreations);
    }

    [Fact]
    public async Task TabBoundToADeletedProfile_SaysSo()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));

        await DeleteAsync("dev");
        var error = await RunQueryAsync(presenter);

        Assert.NotNull(error);
        Assert.Contains("'dev' was deleted, replaced, or its sign-in details changed", error);
        var unbound = await Assert.ThrowsAsync<PpdsException>(
            () => _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, unbound.ErrorCode);
        Assert.Contains("'dev' no longer exists", unbound.UserMessage);
        Assert.Equal(1, NamedCreations);
    }

    [Fact]
    public async Task ScreenBoundToADeletedProfile_ThatWasRecreated_SaysSo_UntilAProfileIsChosenForIt()
    {
        await SeedAsync();
        using var screen = new StubScreen(_session, Url) { ProfileName = "dev" };
        var alices = await screen.ProviderAsync();

        await DeleteAndRecreateAsync("dev", "bob@contoso.com");

        var refused = await Assert.ThrowsAsync<PpdsException>(screen.ProviderAsync);
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, refused.ErrorCode);
        Assert.Equal(1, NamedCreations);

        // Choosing the profile for the tab again (the status bar's profile selector) is the user asking for it.
        screen.ProfileName = "dev";
        Assert.NotSame(alices, await screen.ProviderAsync());
        Assert.Equal(2, NamedCreations);
    }

    [Fact]
    public async Task RenamedProfile_TabKeepsWorking_AsTheSameAccount_OnTheSameProvider()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));
        var original = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        await _session.GetProfileService().UpdateProfileAsync("dev", "dev-renamed");

        Assert.Null(await RunQueryAsync(presenter));
        Assert.Same(original, await _session.GetServiceProviderAsync(Url, "dev-renamed", CancellationToken.None));
        Assert.Equal(1, NamedCreations);
    }

    [Fact]
    public async Task RenamedProfile_WhoseOldNameIsTakenByAnotherAccount_EachKeepsItsOwnAccount()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));
        var alices = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        await _session.GetProfileService().UpdateProfileAsync("dev", "alice");
        var collection = await _profiles.Store.LoadAsync();
        collection.Add(Account("dev", "bob@contoso.com"));
        await _profiles.Store.SaveAsync(collection);

        // The tab opened as "dev" stays with Alice (now "alice"); a new request for "dev" is Bob's.
        Assert.Null(await RunQueryAsync(presenter));
        Assert.Equal(1, NamedCreations);
        var bobs = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);
        Assert.NotSame(alices, bobs);
        Assert.Same(alices, await _session.GetServiceProviderAsync(Url, "alice", CancellationToken.None));
        Assert.Equal(2, NamedCreations);
    }

    [Fact]
    public async Task ProfileSignedInAsAnotherAccount_TabIsRefused_ANewRequestGetsANewProvider()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));
        var alices = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        // The same profile now records another signed-in account.
        var collection = await _profiles.Store.LoadAsync();
        var profile = collection.GetByName("dev")!;
        profile.Username = "bob@contoso.com";
        profile.HomeAccountId = "bob-home-account";
        await _profiles.Store.SaveAsync(collection);

        var error = await RunQueryAsync(presenter);
        Assert.NotNull(error);
        Assert.Contains("deleted, replaced, or its sign-in details changed", error);
        Assert.Equal(1, NamedCreations);
        Assert.NotSame(alices, await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None));
        Assert.Equal(2, NamedCreations);
    }

    [Fact]
    public async Task ReauthenticatingATabWhoseProfileWasReplaced_IsRefused_BeforeAnythingIsDisposedOrSignedIn()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));
        var alices = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        await DeleteAndRecreateAsync("dev", "bob@contoso.com");

        var refused = await Assert.ThrowsAsync<PpdsException>(
            () => _session.InvalidateAndReauthenticateAsync(presenter.Profile, Url, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, refused.ErrorCode);
        Assert.Equal(1, NamedCreations);
        Assert.NotNull(alices.GetService<ISqlQueryService>()); // not disposed by the refused call
    }

    [Fact]
    public async Task ReauthenticatingATab_RebuildsItsOwnAccountsProvider()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));
        var before = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        await _session.InvalidateAndReauthenticateAsync(presenter.Profile, Url, CancellationToken.None);

        Assert.Throws<ObjectDisposedException>(() => before.GetService<ISqlQueryService>());
        Assert.NotSame(before, await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None));
        Assert.Equal(2, NamedCreations);
    }

    [Fact]
    public async Task CrossEnvironmentPartOfAQuery_IsRefused_WhenItsProfileWasReplacedMeanwhile()
    {
        var factory = new MockServiceProviderFactory(services =>
        {
            services.AddSingleton<ISqlQueryService>(_ =>
                new SqlQueryService(new Mock<IQueryExecutor>().Object, new InactiveFakeShakedownGuard()));
            services.AddSingleton(new Mock<IQueryExecutor>().Object);
            return services;
        });
        await using var session = NewSession(factory);
        await _profiles.SeedProfilesAsync("dev", Account("dev", "alice@contoso.com"));
        await _envStore.SaveConfigAsync(TargetUrl, label: "TARGET");
        await session.InitializeAsync();

        var service = (SqlQueryService)await session.GetSqlQueryServiceAsync(Url, CancellationToken.None);
        Assert.NotNull(service.RemoteExecutorFactory!("TARGET"));
        Assert.Equal(2, factory.CreationLog.Count);

        await session.InvalidateAsync(TargetUrl);
        await DeleteAndRecreateAsync("dev", "bob@contoso.com");

        var refused = Assert.Throws<PpdsException>(() => service.RemoteExecutorFactory!("TARGET"));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, refused.ErrorCode);
        Assert.Equal(2, factory.CreationLog.Count);
    }

    [Fact]
    public async Task ChangeMadeByAnotherProcess_IsHonoured_OnceTheSessionsStoreReadsTheFileAgain()
    {
        await SeedAsync();
        using var presenter = new SqlQueryPresenter(_session, Url, "dev");
        Assert.Null(await RunQueryAsync(presenter));
        var alices = await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None);

        // The CLI (another process) deletes "dev" and creates it again for another account.
        using (var otherProcess = new ProfileStore(_profiles.Store.FilePath))
        {
            var collection = await otherProcess.LoadAsync();
            Assert.True(collection.RemoveByName("dev"));
            collection.Add(Account("dev", "bob@contoso.com"));
            await otherProcess.SaveAsync(collection);
        }

        // The session's store reads the file on every load (#1828); clearing its cache changes nothing.
        _profiles.Store.ClearCache();

        var error = await RunQueryAsync(presenter);
        Assert.NotNull(error);
        Assert.Contains("deleted, replaced, or its sign-in details changed", error);
        Assert.NotSame(alices, await _session.GetServiceProviderAsync(Url, "dev", CancellationToken.None));
    }

    [Fact]
    public async Task ChangeMadeByAnotherProcess_NewConnectionsForTheTab_AreRefused_NotMadeAsTheNewAccount()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        var otherTab = new ProfileBinding("dev");
        var alices = await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);
        Assert.Same(alices, await session.GetServiceProviderAsync(Url, otherTab, CancellationToken.None));

        // The CLI (another process) deletes "dev" and creates it again for Bob. The session's store reads the file on
        // every load (#1828), so the tab's next request sees it, as when this TUI's own profile dialog does it.
        using (var otherProcess = new ProfileStore(_profiles.Store.FilePath))
        {
            var collection = await otherProcess.LoadAsync();
            Assert.True(collection.RemoveByName("dev"));
            collection.Add(Account("dev", "bob@contoso.com"));
            await otherProcess.SaveAsync(collection);
        }

        // The tab is refused on its own environment, a new environment (the cross-environment part of a query) and
        // re-authentication, before anything is built or signed in: not served as Alice, not made as Bob.
        var sameEnvironment = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(Url, tab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, sameEnvironment.ErrorCode);
        Assert.Contains("'dev' was deleted, replaced, or its sign-in details changed", sameEnvironment.UserMessage);
        var crossEnvironment = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, crossEnvironment.ErrorCode);
        var reauth = await Assert.ThrowsAsync<PpdsException>(
            () => session.InvalidateAndReauthenticateAsync(tab, Url, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, reauth.ErrorCode);
        var other = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(Url, otherTab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, other.ErrorCode);

        Assert.Equal(new[] { "alice@contoso.com" }, factory.SignedInAs);
        Assert.NotNull(alices.GetService<ResolvedConnectionInfo>()); // not disposed by the refusals
    }

    [Fact]
    public async Task ChangeMadeByAnotherProcess_WhileATabConnects_IsRefused_NotMadeAsTheNewAccount()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        var alices = await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);

        // The CLI (another process) re-creates "dev" for Bob after the session read the file for this request and
        // before the factory reads it.
        factory.BeforeNextRead = async () =>
        {
            using var otherProcess = new ProfileStore(_profiles.Store.FilePath);
            var collection = await otherProcess.LoadAsync();
            Assert.True(collection.RemoveByName("dev"));
            collection.Add(Account("dev", "bob@contoso.com"));
            await otherProcess.SaveAsync(collection);
        };

        var crossEnvironment = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, crossEnvironment.ErrorCode);
        Assert.Contains("'dev' was changed outside this TUI", crossEnvironment.UserMessage);

        // The provider built as Bob is disposed, not cached; the tab's next request is refused.
        Assert.Equal(new[] { "alice@contoso.com", "bob@contoso.com" }, factory.SignedInAs);
        Assert.Throws<ObjectDisposedException>(() => factory.Built[1].GetService<ResolvedConnectionInfo>());
        await Assert.ThrowsAsync<PpdsException>(() => session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(2, factory.SignedInAs.Count);
        Assert.NotNull(alices.GetService<ResolvedConnectionInfo>());
    }

    [Fact]
    public async Task HomeAccountIdFilledInByAnotherProcess_KeepsTheTabsProvider_AndReleasingRemovedProfilesKeepsIt()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        var alices = await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);

        // The sign-in callback (a store of its own, as ProfileServiceFactory's) records Alice's HomeAccountId.
        await RecordHomeAccountIdAsync("dev", HomeId("alice-oid"));

        Assert.Same(alices, await session.GetServiceProviderAsync(Url, tab, CancellationToken.None));

        // Deleting another profile releases only that profile's providers, not Alice's.
        await DeleteAsync("other");
        await session.ReleaseProvidersOfRemovedProfilesAsync();
        Assert.NotNull(alices.GetService<ResolvedConnectionInfo>());
        Assert.Same(alices, await session.GetServiceProviderAsync(Url, tab, CancellationToken.None));
        Assert.Equal(new[] { "alice@contoso.com" }, factory.SignedInAs);
    }

    /// <summary>
    /// Sign-in records whatever account it got. After Alice's id was recorded (the tab is moved to it), a sign-in
    /// elsewhere that got Bob records Bob's id on the same profile, whose Username and ObjectId still say Alice: the
    /// tab is refused, also for a new connection, and nothing is built from the profile carrying Bob's id.
    /// </summary>
    [Fact]
    public async Task HomeAccountIdChangedToAnotherAccountsId_AfterTheTabsOwnWasRecorded_IsRefused()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        var alices = await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);

        await RecordHomeAccountIdAsync("dev", HomeId("alice-oid"));
        Assert.Same(alices, await session.GetServiceProviderAsync(Url, tab, CancellationToken.None));

        await RecordHomeAccountIdAsync("dev", HomeId("bob-oid"));

        var newConnection = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, newConnection.ErrorCode);
        Assert.Contains("deleted, replaced, or its sign-in details changed", newConnection.UserMessage);
        await Assert.ThrowsAsync<PpdsException>(() => session.GetServiceProviderAsync(Url, tab, CancellationToken.None));
        await Assert.ThrowsAsync<PpdsException>(
            () => session.InvalidateAndReauthenticateAsync(tab, Url, CancellationToken.None));
        Assert.Equal(new[] { "alice@contoso.com" }, factory.SignedInAs);
    }

    /// <summary>
    /// The same, when the tab never saw Alice's id: an id recorded later counts as the profile's own account only when it
    /// begins with the profile's ObjectId, so Bob's id on Alice's profile is refused at once.
    /// </summary>
    [Fact]
    public async Task HomeAccountIdOfAnotherAccount_RecordedOnTheTabsProfile_IsRefused()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);

        await RecordHomeAccountIdAsync("dev", HomeId("bob-oid"));

        var refused = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, refused.ErrorCode);
        Assert.Equal(new[] { "alice@contoso.com" }, factory.SignedInAs);
    }

    /// <summary>
    /// A profile without an ObjectId (for example one written by an older version) gives no evidence whose id was
    /// recorded, so the tab is refused and the user opens a new tab, rather than going on as an unknown account.
    /// </summary>
    [Fact]
    public async Task HomeAccountIdRecordedOnAProfileWithoutAnObjectId_IsRefused()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        var dev = Account("dev", "alice@contoso.com");
        dev.ObjectId = null;
        await _profiles.SeedProfilesAsync("other", Account("other", "carol@contoso.com"), dev);
        var tab = new ProfileBinding("dev");
        await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);

        await RecordHomeAccountIdAsync("dev", HomeId("alice-oid"));

        var refused = await Assert.ThrowsAsync<PpdsException>(
            () => session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, refused.ErrorCode);
        Assert.Contains("Open a new tab", refused.UserMessage);
    }

    [Fact]
    public async Task HomeAccountIdFilledInByAnotherProcess_ForTheSameAccount_IsNotRefused()
    {
        var factory = new FileReadingFactory(_profiles.Store.FilePath);
        await using var session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, Guid.NewGuid().ToString("N") + ".json")), factory);
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        await session.GetServiceProviderAsync(Url, tab, CancellationToken.None);

        // Signing in elsewhere records the account's HomeAccountId (its ObjectId, a dot and its tenant), which the
        // profile did not have when the tab connected.
        using (var otherProcess = new ProfileStore(_profiles.Store.FilePath))
        {
            var collection = await otherProcess.LoadAsync();
            collection.GetByName("dev")!.HomeAccountId = HomeId("alice-oid");
            await otherProcess.SaveAsync(collection);
        }

        Assert.NotNull(await session.GetServiceProviderAsync(TargetUrl, tab, CancellationToken.None));
        Assert.Equal(new[] { "alice@contoso.com", "alice@contoso.com" }, factory.SignedInAs);
    }

    [Fact]
    public async Task EnvironmentDetailsDialog_ForATabWhoseProfileWasReplaced_IsRefused_NotShownAsTheNewAccount()
    {
        await SeedAsync();
        using var screen = new StubScreen(_session, Url) { ProfileName = "dev" };
        await screen.ProviderAsync();
        await DeleteAndRecreateAsync("dev", "bob@contoso.com");

        // TuiShell opens the dialog with the current tab's binding; this is how the dialog connects with it.
        var refused = await Assert.ThrowsAsync<PpdsException>(() =>
            PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.ConnectAsync(_session, Url, screen.ProfileBinding, CancellationToken.None));

        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, refused.ErrorCode);
        Assert.Equal(1, NamedCreations);
    }

    /// <summary>
    /// The details dialog labelled its connection with the active profile in the file, so a selection made by another
    /// process showed that account on a connection made as the tab's. A tab opened for a profile and one on the
    /// session's default keep both their connection and their labels.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnvironmentDetailsDialog_KeepsItsConnectionAndLabels_WhenAnotherProfileIsSelectedElsewhere(
        bool onTheSessionsDefault)
    {
        var dev = Account("dev", "alice@contoso.com");
        dev.Environment!.Type = "Sandbox";
        var other = Account("other", "carol@contoso.com");
        other.Environment!.Type = "Production";
        await _profiles.SeedProfilesAsync("dev", other, dev);

        // The first profile added to a collection becomes the active one, so "dev" is selected here and saved.
        var seeded = await _profiles.Store.LoadAsync();
        seeded.SetActiveByName("dev");
        await _profiles.Store.SaveAsync(seeded);
        using (var fresh = new ProfileStore(_profiles.Store.FilePath))
        {
            var saved = await fresh.LoadAsync();
            Assert.Equal("dev", saved.ActiveProfileName);
            Assert.Equal(saved.GetByName("dev")!.Index, saved.ActiveProfileIndex);
        }

        await _session.InitializeAsync();
        var tab = new ProfileBinding(onTheSessionsDefault ? null : "dev");
        var before = await PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.ConnectAsync(_session, Url, tab, CancellationToken.None);
        Assert.Equal(
            ("alice@contoso.com", "Sandbox"),
            PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.GetProfileLabels(before.Profile, Url));

        using (var otherProcess = new ProfileStore(_profiles.Store.FilePath))
        {
            var collection = await otherProcess.LoadAsync();
            collection.SetActiveByName("other");
            await otherProcess.SaveAsync(collection);
        }

        var after = await PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.ConnectAsync(_session, Url, tab, CancellationToken.None);

        Assert.Same(before.Provider, after.Provider);
        Assert.Equal(
            ("alice@contoso.com", "Sandbox"),
            PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.GetProfileLabels(after.Profile, Url));
        Assert.Equal("dev", _session.CurrentProfileName);
        Assert.Equal("other", (await _profiles.Store.LoadAsync()).ActiveProfile!.Name); // the selection made elsewhere stays
    }

    [Fact]
    public async Task EnvironmentDetailsDialog_DoesNotShowTheTypeOfAnEnvironmentSelectedElsewhere_OnTheTabsEnvironment()
    {
        await SeedAsync();
        var tab = new ProfileBinding("dev");
        await PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.ConnectAsync(_session, Url, tab, CancellationToken.None);

        using (var otherProcess = new ProfileStore(_profiles.Store.FilePath))
        {
            var collection = await otherProcess.LoadAsync();
            var selected = PPDS.Auth.Profiles.EnvironmentInfo.Create(TargetUrl, "Target");
            selected.Type = "Production";
            collection.GetByName("dev")!.Environment = selected;
            await otherProcess.SaveAsync(collection);
        }

        var connection = await PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.ConnectAsync(_session, Url, tab, CancellationToken.None);
        var (connectedAs, environmentType) =
            PPDS.Cli.Tui.Dialogs.EnvironmentDetailsDialog.GetProfileLabels(connection.Profile, Url);

        Assert.Equal("alice@contoso.com", connectedAs);
        Assert.Null(environmentType);
    }

    /// <summary>
    /// Loads the profile again by name from the file for every provider, as the real factory
    /// (<c>ProfileServiceFactory.CreateFromProfileAsync</c>) does, and reports it as <see cref="ResolvedConnectionInfo"/>.
    /// </summary>
    private sealed class FileReadingFactory : IServiceProviderFactory
    {
        private readonly string _filePath;

        public FileReadingFactory(string filePath) => _filePath = filePath;

        public List<string?> SignedInAs { get; } = new();

        public List<ServiceProvider> Built { get; } = new();

        /// <summary>Runs once, just before the next read of the file: another process changing it meanwhile.</summary>
        public Func<Task>? BeforeNextRead { get; set; }

        public async Task<ServiceProvider> CreateAsync(
            string? profileName,
            string environmentUrl,
            Action<DeviceCodeInfo>? deviceCodeCallback = null,
            Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>? beforeInteractiveAuth = null,
            CancellationToken cancellationToken = default)
        {
            var beforeRead = BeforeNextRead;
            BeforeNextRead = null;
            if (beforeRead is not null)
            {
                await beforeRead();
            }

            using var store = new ProfileStore(_filePath);
            var collection = await store.LoadAsync(cancellationToken);
            var profile = (profileName is null ? collection.ActiveProfile : collection.GetByNameOrIndex(profileName))
                ?? throw new InvalidOperationException($"Profile '{profileName}' not found.");
            SignedInAs.Add(profile.Username);

            var services = new ServiceCollection();
            services.AddSingleton(new ResolvedConnectionInfo { Profile = profile, EnvironmentUrl = environmentUrl });
            services.AddSingleton<ISqlQueryService, FakeSqlQueryService>();
            var provider = services.BuildServiceProvider();
            Built.Add(provider);
            return provider;
        }
    }

    /// <summary>A screen, as every non-SQL tab gets its provider through <see cref="TuiScreenBase"/>.</summary>
    private sealed class StubScreen : TuiScreenBase
    {
        public StubScreen(InteractiveSession session, string environmentUrl)
            : base(session, environmentUrl)
        {
        }

        public override string Title => "Stub";

        public Task<ServiceProvider> ProviderAsync() => GetProviderAsync(CancellationToken.None);

        protected override void RegisterHotkeys(PPDS.Cli.Tui.Infrastructure.IHotkeyRegistry registry)
        {
        }
    }
}
