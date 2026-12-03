using System.IO;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.History;
using PPDS.Cli.Services.Profile;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Cli.Tui.Screens;
using PPDS.Dataverse.Query;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.Tui;

/// <summary>
/// Issue #1824: choosing another profile rebound the active tab in place, so the tab and status bar named the new
/// profile and environment while the SQL screen's presenter went on running queries and confirmed writes on the old
/// ones. A tab's profile and environment are now fixed when it is created, and choosing a profile gives it a tab of
/// its own. These tests run the shell's own code: <see cref="ProfileSwitchFlow"/> (what the profile selector does),
/// <see cref="TabManager.AddScreen"/> (every way of opening a tab) and <see cref="TabManager.ShowActiveTabIn"/>
/// (the status bar on a tab change). Only the Terminal.Gui parts are replaced: <see cref="SqlTab"/> stands for
/// <see cref="SqlQueryScreen"/>, built from the same base constructor, and the UI thread runs actions at once.
/// </summary>
[Trait("Category", "TuiUnit")]
public sealed class ProfileSwitchTabBindingTests : IDisposable
{
    private const string UrlA = "https://env-a.crm.dynamics.com";
    private const string UrlB = "https://env-b.crm.dynamics.com";
    private const string Select = "SELECT accountid FROM account";

    private readonly TempProfileStore _profiles;
    private readonly EnvironmentConfigStore _envStore;
    private readonly MockServiceProviderFactory _factory;
    private readonly InteractiveSession _session;
    private readonly TabManager _tabs;
    private readonly List<string> _messages = new();

    public ProfileSwitchTabBindingTests()
    {
        _profiles = new TempProfileStore();
        _envStore = new EnvironmentConfigStore(Path.Combine(_profiles.TempDirectory, "environments.json"));
        _factory = new MockServiceProviderFactory();
        _session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, "tui-state.json")), _factory);
        _tabs = new TabManager(new TuiThemeService());

        // As TuiShell.OnActiveTabChanged does.
        _tabs.ActiveTabChanged += () => _tabs.ShowActiveTabIn(_session);
    }

    public void Dispose()
    {
        _tabs.Dispose();
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _envStore.Dispose();
        _profiles.Dispose();
    }

    private static AuthProfile Account(string name, string user, string? url, string? envName)
    {
        var profile = TempProfileStore.CreateTestProfile(name, environmentUrl: url, environmentName: envName);
        profile.Username = user;
        return profile;
    }

    /// <summary>
    /// Profile "a" (Alice, environment A) is active; "b" (Bob) has environment B; "c" (Carol) has none. Starts the
    /// session and opens the startup tab as the TUI does.
    /// </summary>
    private async Task<SqlTab> StartOnAAsync()
    {
        await _profiles.SeedProfilesAsync(
            "a",
            Account("a", "alice@contoso.com", UrlA, "Env A"),
            Account("b", "bob@contoso.com", UrlB, "Env B"),
            Account("c", "carol@contoso.com", null, null));
        await _session.InitializeAsync();
        return NewTab();
    }

    /// <summary>Ctrl+T, the Tools menu and the startup tab: a screen built with the session only.</summary>
    private SqlTab NewTab()
    {
        var tab = new SqlTab(_session);
        _tabs.AddScreen(tab, _session);
        return tab;
    }

    /// <summary>The environment selector opening a tab on an environment no tab shows.</summary>
    private SqlTab NewTabOnEnvironment(string url, string name)
    {
        var tab = new SqlTab(_session, url, name);
        _tabs.AddScreen(tab, _session);
        return tab;
    }

    /// <summary>Choosing a profile in the profile selector, with the summary the selector returns.</summary>
    private async Task<(ProfileSwitchAction? Action, SqlTab? Opened)> ChooseAsync(string name)
    {
        var chosen = (await _session.GetProfileService().GetProfilesAsync()).Single(p => p.Name == name);
        SqlTab? opened = null;
        var action = await ProfileSwitchFlow.RunAsync(
            _session,
            _tabs,
            chosen,
            run => run(),
            (profile, tabProfile) =>
            {
                // As TuiShell.OpenSqlTabForProfile does.
                opened = new SqlTab(_session, profile.EnvironmentUrl, profile.EnvironmentName, tabProfile);
                _tabs.AddScreen(opened, _session);
            },
            _messages.Add);
        return (action, opened);
    }

    private async Task<FakeSqlQueryService> FakeOnAsync(string url, string profile)
    {
        var provider = await _session.GetServiceProviderAsync(url, new ProfileBinding(profile), CancellationToken.None);
        return (FakeSqlQueryService)provider.GetRequiredService<ISqlQueryService>();
    }

    /// <summary>The queries the provider for this profile and environment ran.</summary>
    private async Task<IReadOnlyList<SqlQueryRequest>> QueriesRunOnAsync(string url, string profile) =>
        (await FakeOnAsync(url, profile)).ExecutedQueries;

    private static async Task RunAsync(SqlQueryPresenter presenter, string sql) =>
        Assert.Null(await RunForErrorAsync(presenter, sql));

    /// <summary>Runs the statement; returns the error the screen would show, or null.</summary>
    private static async Task<string?> RunForErrorAsync(SqlQueryPresenter presenter, string sql)
    {
        string? error = null;
        void OnError(string message) => error = message;
        presenter.ErrorOccurred += OnError;
        try
        {
            await presenter.ExecuteAsync(sql, CancellationToken.None);
        }
        finally
        {
            presenter.ErrorOccurred -= OnError;
        }

        return error;
    }

    [Fact]
    public async Task AfterChoosingAProfile_EachTab_RunsOnTheEnvironmentAndProfileItShows()
    {
        var tabA = await StartOnAAsync();

        var (action, tabB) = await ChooseAsync("b");

        // The tab that was open still shows A, as profile "a", and runs there.
        Assert.Equal(ProfileSwitchAction.OpenTab, action);
        Assert.NotNull(tabB);
        Assert.Equal("SQL Query - Env A", tabA.Title);
        Assert.Equal(UrlA, _tabs.Tabs[0].EnvironmentUrl);
        Assert.Equal("a", _tabs.Tabs[0].ProfileName);
        await RunAsync(tabA.Presenter, Select);
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));

        // Saving that query to history goes through the tab's own provider: once it is saved, no connection has been
        // built on A as any profile other than the tab's ("b" is now the session default).
        var history = (FakeQueryHistoryService)(await _session.GetServiceProviderAsync(UrlA, new ProfileBinding("a"), CancellationToken.None))
            .GetRequiredService<IQueryHistoryService>();
        await HangBackstop.WaitAsync(history.FirstAdded, "tab A's history save");
        Assert.All(_factory.CreationLog.Where(c => c.EnvironmentUrl == UrlA), c => Assert.Equal("a", c.ProfileName));

        // The chosen profile's tab is active, shows B, and runs there as "b"; the status bar says so.
        Assert.Equal("SQL Query - Env B", tabB!.Title);
        Assert.Same(tabB, _tabs.ActiveTab!.Screen);
        Assert.Equal("bob@contoso.com", _session.CurrentProfileIdentity);
        Assert.Equal(UrlB, _session.CurrentEnvironmentUrl);
        await RunAsync(tabB.Presenter, Select);
        Assert.Single(await QueriesRunOnAsync(UrlB, "b"));

        Assert.DoesNotContain(_factory.CreationLog, c => c.EnvironmentUrl == UrlB && c.ProfileName == "a");
        Assert.Empty(await QueriesRunOnAsync(UrlA, "b"));
        Assert.Empty(await QueriesRunOnAsync(UrlB, "a"));
    }

    [Fact]
    public async Task AConfirmedWrite_AfterChoosingAProfile_GoesToTheEnvironmentTheTabShows()
    {
        var tabA = await StartOnAAsync();
        await ChooseAsync("b");

        // The user goes back to the first tab, sees "Env A" and profile a, confirms a DELETE.
        _tabs.ActivateTab(0);
        Assert.Equal("SQL Query - Env A", tabA.Title);
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);
        tabA.Presenter.ConfirmDml();
        await RunAsync(tabA.Presenter, "DELETE FROM account WHERE name = 'x'");

        var write = Assert.Single(await QueriesRunOnAsync(UrlA, "a"));
        Assert.True(write.DmlSafety!.IsConfirmed);
        Assert.DoesNotContain(_factory.CreationLog, c => c.EnvironmentUrl == UrlB && c.ProfileName == "a");
    }

    [Fact]
    public async Task ChoosingAProfile_WhileAQueryIsRunning_LeavesThatQueryAndItsTabOnTheirEnvironment()
    {
        var tabA = await StartOnAAsync();
        _factory.CreateDelay = TimeSpan.FromMilliseconds(200);

        var running = tabA.Presenter.ExecuteAsync(Select, CancellationToken.None);
        await ChooseAsync("b");
        await running;

        _factory.CreateDelay = TimeSpan.Zero;
        Assert.Equal("SQL Query - Env A", tabA.Title);
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));
        Assert.DoesNotContain(_factory.CreationLog, c => c.EnvironmentUrl == UrlB && c.ProfileName == "a");
    }

    [Fact]
    public async Task ReauthenticatingTheFirstTab_AfterChoosingAProfile_RebuildsItsOwnProfileOnItsOwnEnvironment()
    {
        var tabA = await StartOnAAsync();
        await RunAsync(tabA.Presenter, Select);
        await ChooseAsync("b");
        _factory.Reset();

        // As SqlQueryScreen.HandleReauthAndRetryAsync does, with the screen's environment and the presenter's binding.
        await _session.InvalidateAndReauthenticateAsync(tabA.Presenter.Profile, tabA.EnvironmentUrl, CancellationToken.None);

        // (Choosing "b" also warms "b" on environment B in the background; that is not this tab's.)
        var rebuilt = Assert.Single(_factory.CreationLog, c => c.EnvironmentUrl == UrlA);
        Assert.Equal("a", rebuilt.ProfileName);
        Assert.DoesNotContain(_factory.CreationLog, c => c.ProfileName == "a" && c.EnvironmentUrl != UrlA);
    }

    [Fact]
    public async Task ChoosingTheStartupTabsProfile_ActivatesThatTab_AlthoughTheSelectorNamesItDifferently()
    {
        var tabA = await StartOnAAsync();
        var (_, tabB) = await ChooseAsync("b");
        Assert.Same(tabB, _tabs.ActiveTab!.Screen);

        // The startup tab holds "a"; the selector returns "[1] a". Both sign in as Alice.
        var (action, opened) = await ChooseAsync("a");

        Assert.Equal(ProfileSwitchAction.ActivateTab, action);
        Assert.Null(opened);
        Assert.Same(tabA, _tabs.ActiveTab!.Screen);
        Assert.Equal(2, _tabs.TabCount);
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);
        Assert.Equal(UrlA, _session.CurrentEnvironmentUrl);
    }

    [Fact]
    public async Task ChoosingAProfileWithoutEnvironment_KeepsTheTabs_AndANewTab_ShowsAndRunsAsThatProfile()
    {
        var tabA = await StartOnAAsync();

        var (action, opened) = await ChooseAsync("c");

        Assert.Equal(ProfileSwitchAction.KeepTabs, action);
        Assert.Null(opened);
        Assert.Contains(_messages, m => m.Contains("[3] c has no environment", StringComparison.Ordinal));
        Assert.Same(tabA, _tabs.ActiveTab!.Screen);
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);

        // Ctrl+T: the new tab is bound to "c", so it shows Carol, in the tab and the status bar.
        var tabC = NewTab();
        Assert.Equal("[3] c", tabC.ProfileName);
        Assert.Equal("carol@contoso.com", _tabs.ActiveTab!.ProfileIdentity);
        Assert.Equal("carol@contoso.com", _session.CurrentProfileIdentity);
        Assert.Equal("[3] c", _session.CurrentProfileName);
        await tabC.ProviderAsync();
        Assert.Contains(_factory.CreationLog, c => c.ProfileName == "[3] c" && c.EnvironmentUrl == UrlA);
    }

    [Fact]
    public async Task ReturningToTheFirstTab_ThenOpeningATab_ShowsTheProfileTheNewTabRunsAs()
    {
        await StartOnAAsync();
        await ChooseAsync("b");
        _tabs.ActivateTab(0);
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);

        // Ctrl+T (and the Tools menu): bound to the default profile, now "b".
        var viaNewTab = NewTab();
        Assert.Equal("[2] b", viaNewTab.ProfileName);
        Assert.Equal("bob@contoso.com", _tabs.ActiveTab!.ProfileIdentity);
        Assert.Equal("bob@contoso.com", _session.CurrentProfileIdentity);

        // The environment selector, opening a tab on an environment no tab shows: also bound to "b".
        var viaSelector = NewTabOnEnvironment("https://env-x.crm.dynamics.com", "Env X");
        Assert.Equal("[2] b", viaSelector.ProfileName);
        Assert.Equal("bob@contoso.com", _tabs.ActiveTab!.ProfileIdentity);
        Assert.Equal("bob@contoso.com", _session.CurrentProfileIdentity);
    }

    [Fact]
    public async Task RowsLoadedInATab_AreActedOnInTheEnvironmentTheyCameFrom_AfterChoosingAProfile()
    {
        var tabA = await StartOnAAsync();
        var id = Guid.NewGuid().ToString();
        (await FakeOnAsync(UrlA, "a")).NextResult = OneRow(id);
        IReadOnlyList<IReadOnlyDictionary<string, QueryValue>>? rows = null;
        tabA.Presenter.StreamingRowsReady += (loaded, _, _, _) => rows = loaded;
        await RunAsync(tabA.Presenter, Select);
        Assert.NotNull(rows);

        await ChooseAsync("b");
        _tabs.ActivateTab(0);

        // Act on the loaded row: a confirmed UPDATE of that record, from the tab that shows Env A.
        var rowId = rows![0]["accountid"].Value?.ToString();
        Assert.Equal(id, rowId);
        tabA.Presenter.ConfirmDml();
        await RunAsync(tabA.Presenter, $"UPDATE account SET name = 'x' WHERE accountid = '{rowId}'");

        var onA = await QueriesRunOnAsync(UrlA, "a");
        Assert.Equal(2, onA.Count);
        Assert.Contains(rowId!, onA[1].Sql, StringComparison.Ordinal);
        Assert.Empty(await QueriesRunOnAsync(UrlB, "b"));
        Assert.Empty(await QueriesRunOnAsync(UrlB, "a"));
    }

    [Fact]
    public async Task WhileATabIsOpen_ChoosingAProfile_ChangesTheStatusBarOnlyThroughItsTab()
    {
        await StartOnAAsync();
        var shown = new List<string?>();
        _session.ProfileChanged += name => shown.Add(name);

        await _session.SetActiveProfileAsync("[2] b", UrlB, "Env B", updateDisplay: false);

        Assert.Empty(shown);
        Assert.Equal("a", _session.CurrentProfileName);
        Assert.Equal(UrlA, _session.CurrentEnvironmentUrl);
        Assert.Equal("[2] b", _session.DefaultProfile.Name);
        Assert.Equal("bob@contoso.com", _session.DefaultProfile.IdentityDisplay);
        Assert.NotNull(_session.DefaultProfile.SignInIdentity);
        Assert.Equal((await _session.GetTabProfileAsync("b", CancellationToken.None)).SignInIdentity, _session.DefaultProfile.SignInIdentity);
    }

    [Fact]
    public async Task ATabThatRanNothing_WhoseProfileWasRecreatedForAnotherAccount_IsRefused_AndChoosingTheProfileOpensANewTab()
    {
        var tabA = await StartOnAAsync();
        await ChooseAsync("b");

        // Profile "a" is deleted and created again under the same name for Dave; the first tab has run nothing.
        var collection = await _profiles.Store.LoadAsync();
        Assert.True(collection.RemoveByName("a"));
        collection.Add(Account("a", "dave@contoso.com", UrlA, "Env A"));
        await _profiles.Store.SaveAsync(collection);

        // Choosing "a" does not activate the first tab, which shows Alice: it opens a tab for Dave.
        var (action, tabDave) = await ChooseAsync("a");
        Assert.Equal(ProfileSwitchAction.OpenTab, action);
        Assert.NotNull(tabDave);
        Assert.Equal("dave@contoso.com", _tabs.ActiveTab!.ProfileIdentity);
        Assert.Equal("dave@contoso.com", _session.CurrentProfileIdentity);

        // Going back to the first tab, it still shows Alice; a confirmed DELETE there is refused, not run as Dave.
        _tabs.ActivateTab(0);
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);
        tabA.Presenter.ConfirmDml();
        var error = await RunForErrorAsync(tabA.Presenter, "DELETE FROM account WHERE name = 'x'");
        Assert.NotNull(error);
        Assert.Contains("'a' was deleted, replaced, or its sign-in details changed since this tab was opened", error);
        Assert.Empty(await QueriesRunOnAsync(UrlA, "a"));

        // Dave's tab runs as Dave.
        await RunAsync(tabDave!.Presenter, Select);
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));
    }

    [Fact]
    public async Task ANonSqlTab_AfterChoosingAProfileAndReturning_SendsItsRequestAsItsOwnProfileAndEnvironment()
    {
        await StartOnAAsync();
        var other = new RequestTab(_session);
        _tabs.AddScreen(other, _session);
        await ChooseAsync("b");

        // Back to the non-SQL tab, which still shows Env A and Alice; its next request goes there as "a".
        _tabs.ActivateTab(1);
        Assert.Same(other, _tabs.ActiveTab!.Screen);
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);
        await other.SendRequestAsync();

        // Nothing was built on A as another profile (checked before the lookups below, which build providers).
        Assert.All(_factory.CreationLog.Where(c => c.EnvironmentUrl == UrlA), c => Assert.Equal("a", c.ProfileName));
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));
        Assert.Empty(await QueriesRunOnAsync(UrlB, "b"));
    }

    [Fact]
    public async Task ATabCreatedAndUsedNormally_RunsAsItsProfile_OnOneProvider()
    {
        var tabA = await StartOnAAsync();

        await RunAsync(tabA.Presenter, Select);
        tabA.Presenter.ConfirmDml();
        await RunAsync(tabA.Presenter, "DELETE FROM account WHERE name = 'x'");
        var second = NewTab();
        await RunAsync(second.Presenter, Select);

        Assert.Equal(3, (await QueriesRunOnAsync(UrlA, "a")).Count);
        var created = Assert.Single(_factory.CreationLog, c => c.ProfileName == "a");
        Assert.Equal(UrlA, created.EnvironmentUrl);
    }

    [Fact]
    public async Task StartupWithOneProfile_TheStartupTabAndANewTab_ShowAndRunAsThatProfile()
    {
        await _profiles.SeedProfilesAsync("only", Account("only", "alice@contoso.com", UrlA, "Env A"));
        await _session.InitializeAsync();

        var startup = NewTab();
        Assert.Equal("alice@contoso.com", _session.CurrentProfileIdentity);
        await RunAsync(startup.Presenter, Select);
        var next = NewTab();
        await RunAsync(next.Presenter, Select);

        Assert.Equal("only", next.ProfileName);
        Assert.Equal("alice@contoso.com", _tabs.ActiveTab!.ProfileIdentity);
        Assert.Equal(2, (await QueriesRunOnAsync(UrlA, "only")).Count);
    }

    [Fact]
    public async Task ATabOpenedBeforeTheProfileWasRead_IsRefused_AndChoosingTheProfileOpensANewTab()
    {
        await _profiles.SeedProfilesAsync(
            "a",
            Account("a", "alice@contoso.com", UrlA, "Env A"),
            Account("b", "bob@contoso.com", UrlB, "Env B"));

        // A tab opened while the session is still loading shows no account, so it never runs as one.
        var early = NewTabOnEnvironment(UrlA, "Env A");
        Assert.Null(_tabs.ActiveTab!.ProfileIdentity);
        await _session.InitializeAsync();

        var error = await RunForErrorAsync(early.Presenter, Select);
        Assert.NotNull(error);
        Assert.Contains("opened when its profile could not be read", error);
        Assert.Empty(_factory.CreationLog);

        var (action, opened) = await ChooseAsync("a");
        Assert.Equal(ProfileSwitchAction.OpenTab, action);
        Assert.Equal("alice@contoso.com", _tabs.ActiveTab!.ProfileIdentity);
        await RunAsync(opened!.Presenter, Select);
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));
    }

    private static SqlQueryResult OneRow(string id) => new()
    {
        OriginalSql = Select,
        TranspiledFetchXml = "<fetch><entity name='account'><attribute name='accountid'/></entity></fetch>",
        Result = new QueryResult
        {
            EntityLogicalName = "account",
            Columns = new[] { new QueryColumn { LogicalName = "accountid", DataType = QueryColumnType.Guid } },
            Records = new[] { new Dictionary<string, QueryValue> { ["accountid"] = QueryValue.Simple(id) } },
            Count = 1
        }
    };

    /// <summary>
    /// A SQL tab as <see cref="SqlQueryScreen"/> builds it (the same base constructor; its presenter takes the
    /// screen's environment and profile binding; its title names the screen's environment), without the views.
    /// </summary>
    private sealed class SqlTab : TuiScreenBase
    {
        public SqlTab(InteractiveSession session, string? environmentUrl = null, string? environmentDisplayName = null, TabProfile? profile = null)
            : base(session, environmentUrl, profile)
        {
            if (environmentDisplayName != null)
                EnvironmentDisplayName = environmentDisplayName;
            Presenter = new SqlQueryPresenter(session, EnvironmentUrl ?? string.Empty, ProfileBinding);
        }

        public SqlQueryPresenter Presenter { get; }

        public override string Title => EnvironmentUrl != null
            ? $"SQL Query - {EnvironmentDisplayName ?? EnvironmentUrl}"
            : "SQL Query";

        public Task<ServiceProvider> ProviderAsync() => GetProviderAsync(CancellationToken.None);

        protected override void RegisterHotkeys(IHotkeyRegistry registry)
        {
        }

        protected override void OnDispose() => Presenter.Dispose();
    }

    /// <summary>
    /// A non-SQL tab. Every other screen (solutions, plugin traces, metadata and so on) sends its requests through
    /// <see cref="TuiScreenBase.GetProviderAsync"/> and a service from that provider, as this does; those screens
    /// update their views through Terminal.Gui's main loop before the request, so they cannot run here themselves.
    /// </summary>
    private sealed class RequestTab : TuiScreenBase
    {
        public RequestTab(InteractiveSession session)
            : base(session)
        {
        }

        public override string Title => "Requests";

        public async Task SendRequestAsync()
        {
            var provider = await GetProviderAsync(CancellationToken.None);
            await provider.GetRequiredService<ISqlQueryService>()
                .ExecuteAsync(new SqlQueryRequest { Sql = Select }, CancellationToken.None);
        }

        protected override void RegisterHotkeys(IHotkeyRegistry registry)
        {
        }
    }
}
