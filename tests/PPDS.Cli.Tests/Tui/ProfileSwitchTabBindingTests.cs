using System.IO;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Cli.Tui.Screens;
using Xunit;

namespace PPDS.Cli.Tests.Tui;

/// <summary>
/// Issue #1824: choosing another profile rebound the active tab in place, so the tab and status bar named the new
/// profile and environment while the SQL screen's presenter went on running queries and confirmed writes on the old
/// ones. A tab's profile and environment are now fixed when it is created, and choosing a profile gives it a tab of
/// its own. <see cref="SwitchProfileAsync"/> does what the shell does when a profile is chosen
/// (<c>TuiShell.SetActiveProfileForTabAsync</c>), which needs a Terminal.Gui driver to run itself.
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

    public ProfileSwitchTabBindingTests()
    {
        _profiles = new TempProfileStore();
        _envStore = new EnvironmentConfigStore(Path.Combine(_profiles.TempDirectory, "environments.json"));
        _factory = new MockServiceProviderFactory();
        _session = new InteractiveSession(
            null, _profiles.Store, _envStore,
            new TuiStateStore(Path.Combine(_profiles.TempDirectory, "tui-state.json")), _factory);
        _tabs = new TabManager(new TuiThemeService());
    }

    public void Dispose()
    {
        _tabs.Dispose();
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _envStore.Dispose();
        _profiles.Dispose();
    }

    private static AuthProfile Account(string name, string user, string url, string envName)
    {
        var profile = TempProfileStore.CreateTestProfile(name, environmentUrl: url, environmentName: envName);
        profile.Username = user;
        return profile;
    }

    /// <summary>Profile "a" (Alice, environment A) is active; profile "b" (Bob) has environment B.</summary>
    private async Task<SqlTab> SeedAndOpenTabOnAAsync()
    {
        await _profiles.SeedProfilesAsync(
            "a",
            Account("a", "alice@contoso.com", UrlA, "Env A"),
            Account("b", "bob@contoso.com", UrlB, "Env B"));
        await _session.InitializeAsync();

        var tab = new SqlTab(_session, UrlA, "Env A", profileName: null);
        AddTab(tab, "alice@contoso.com");
        return tab;
    }

    private void AddTab(SqlTab tab, string identity)
    {
        _tabs.AddTab(tab, tab.EnvironmentUrl, tab.EnvironmentDisplayName, tab.ProfileName, identity);

        // As TuiShell.OnActiveTabChanged does: the status bar shows the active tab's profile and environment.
        _session.UpdateDisplayedProfile(tab.ProfileName, identity);
        _session.UpdateDisplayedEnvironment(tab.EnvironmentUrl, tab.EnvironmentDisplayName);
    }

    /// <summary>What the shell does when a profile is chosen in the profile selector.</summary>
    private async Task<SqlTab?> SwitchProfileAsync(string profile, string? url, string? envName, string identity)
    {
        var tabsOpen = _tabs.TabCount > 0;
        await _session.SetActiveProfileAsync(profile, url, envName, updateDisplay: !tabsOpen);

        var plan = _tabs.PlanProfileSwitch(profile, url);
        switch (plan.Action)
        {
            case ProfileSwitchAction.ActivateTab:
                _tabs.ActivateTab(plan.TabIndex);
                return (SqlTab)_tabs.Tabs[plan.TabIndex].Screen;
            case ProfileSwitchAction.OpenTab:
                var tab = new SqlTab(_session, url, envName, profile);
                AddTab(tab, identity);
                return tab;
            default:
                return null;
        }
    }

    /// <summary>The queries the provider for this profile and environment ran (null when it was never built).</summary>
    private async Task<IReadOnlyList<SqlQueryRequest>> QueriesRunOnAsync(string url, string profile)
    {
        var provider = await _session.GetServiceProviderAsync(url, new ProfileBinding(profile), CancellationToken.None);
        return ((FakeSqlQueryService)provider.GetRequiredService<ISqlQueryService>()).ExecutedQueries;
    }

    private static async Task RunAsync(SqlQueryPresenter presenter, string sql)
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

        Assert.Null(error);
    }

    [Fact]
    public async Task AfterAProfileSwitch_EachTab_RunsOnTheEnvironmentAndProfileItShows()
    {
        var tabA = await SeedAndOpenTabOnAAsync();

        var tabB = await SwitchProfileAsync("b", UrlB, "Env B", "bob@contoso.com");

        // The tab that was open still shows A, as profile "a", and runs there.
        Assert.NotNull(tabB);
        Assert.NotSame(tabA, tabB);
        Assert.Equal("SQL Query - Env A", tabA.Title);
        Assert.Equal(UrlA, _tabs.Tabs[0].EnvironmentUrl);
        Assert.Equal("a", _tabs.Tabs[0].ProfileName);
        await RunAsync(tabA.Presenter, Select);
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));

        // The chosen profile's tab shows B and runs there as "b".
        Assert.Equal("SQL Query - Env B", tabB!.Title);
        Assert.Same(tabB, _tabs.ActiveTab!.Screen);
        await RunAsync(tabB.Presenter, Select);
        Assert.Single(await QueriesRunOnAsync(UrlB, "b"));

        Assert.DoesNotContain(_factory.CreationLog, c => c.EnvironmentUrl == UrlB && c.ProfileName == "a");
        Assert.Empty(await QueriesRunOnAsync(UrlA, "b"));
        Assert.Empty(await QueriesRunOnAsync(UrlB, "a"));
    }

    [Fact]
    public async Task AConfirmedWrite_AfterAProfileSwitch_GoesToTheEnvironmentTheTabShows()
    {
        var tabA = await SeedAndOpenTabOnAAsync();
        await SwitchProfileAsync("b", UrlB, "Env B", "bob@contoso.com");

        // The user goes back to the first tab, sees "Env A", confirms a DELETE.
        _tabs.ActivateTab(0);
        Assert.Equal("SQL Query - Env A", tabA.Title);
        tabA.Presenter.ConfirmDml();
        await RunAsync(tabA.Presenter, "DELETE FROM account WHERE name = 'x'");

        var onA = await QueriesRunOnAsync(UrlA, "a");
        var write = Assert.Single(onA);
        Assert.True(write.DmlSafety!.IsConfirmed);
        Assert.DoesNotContain(_factory.CreationLog, c => c.EnvironmentUrl == UrlB && c.ProfileName == "a");
    }

    [Fact]
    public async Task AProfileSwitch_WhileAQueryIsRunning_LeavesThatQueryAndItsTabOnTheirEnvironment()
    {
        var tabA = await SeedAndOpenTabOnAAsync();
        _factory.CreateDelay = TimeSpan.FromMilliseconds(200);

        var running = tabA.Presenter.ExecuteAsync(Select, CancellationToken.None);
        await SwitchProfileAsync("b", UrlB, "Env B", "bob@contoso.com");
        await running;

        _factory.CreateDelay = TimeSpan.Zero;
        Assert.Equal("SQL Query - Env A", tabA.Title);
        Assert.Single(await QueriesRunOnAsync(UrlA, "a"));
        Assert.DoesNotContain(_factory.CreationLog, c => c.EnvironmentUrl == UrlB && c.ProfileName == "a");
    }

    [Fact]
    public async Task ReauthenticatingTheFirstTab_AfterAProfileSwitch_RebuildsItsOwnProfileOnItsOwnEnvironment()
    {
        var tabA = await SeedAndOpenTabOnAAsync();
        await RunAsync(tabA.Presenter, Select);
        await SwitchProfileAsync("b", UrlB, "Env B", "bob@contoso.com");
        _factory.Reset();

        // As SqlQueryScreen.HandleReauthAndRetryAsync does, with the screen's environment and the presenter's binding.
        await _session.InvalidateAndReauthenticateAsync(tabA.Presenter.Profile, tabA.EnvironmentUrl, CancellationToken.None);

        // (Choosing "b" also warms "b" on environment B in the background; that is not this tab's.)
        var rebuilt = Assert.Single(_factory.CreationLog, c => c.EnvironmentUrl == UrlA);
        Assert.Equal("a", rebuilt.ProfileName);
        Assert.DoesNotContain(_factory.CreationLog, c => c.ProfileName == "a" && c.EnvironmentUrl != UrlA);
    }

    [Fact]
    public async Task WhileATabIsOpen_ChoosingAProfile_NeverShowsItInTheStatusBar_BeforeItsTabIsActive()
    {
        await SeedAndOpenTabOnAAsync();
        var shown = new List<string?>();
        _session.ProfileChanged += name => shown.Add(name);
        _session.EnvironmentChanged += (url, _) => shown.Add(url);

        await _session.SetActiveProfileAsync("b", UrlB, "Env B", updateDisplay: false);

        Assert.Empty(shown);
        Assert.Equal("a", _session.CurrentProfileName);
        Assert.Equal(UrlA, _session.CurrentEnvironmentUrl);
        Assert.Equal("b", _session.DefaultProfileName);
    }

    [Fact]
    public async Task ChoosingTheProfileOfAnOpenTab_ActivatesThatTab()
    {
        var tabA = await SeedAndOpenTabOnAAsync();
        var tabB = await SwitchProfileAsync("b", UrlB, "Env B", "bob@contoso.com");

        var again = await SwitchProfileAsync("a", UrlA, "Env A", "alice@contoso.com");

        Assert.Same(tabA, again);
        Assert.Same(tabA, _tabs.ActiveTab!.Screen);
        Assert.Equal(2, _tabs.TabCount);
        Assert.NotNull(tabB);
    }

    [Fact]
    public async Task AScreenWithRows_KeepsActingOnTheEnvironmentItLoadedThemFrom()
    {
        await _profiles.SeedProfilesAsync(
            "a",
            Account("a", "alice@contoso.com", UrlA, "Env A"),
            Account("b", "bob@contoso.com", UrlB, "Env B"));
        await _session.InitializeAsync();
        using var screen = new SqlTab(_session, UrlA, "Env A", profileName: null);
        var loadedFrom = await screen.ProviderAsync();

        await _session.SetActiveProfileAsync("b", UrlB, "Env B", updateDisplay: false);

        // Every screen gets its provider from its own environment and profile at action time.
        Assert.Same(loadedFrom, await screen.ProviderAsync());
        Assert.Equal(UrlA, screen.EnvironmentUrl);
        Assert.Equal("a", screen.ProfileName);
    }

    /// <summary>
    /// A SQL tab as <see cref="SqlQueryScreen"/> builds it (its presenter takes the screen's environment and profile
    /// binding; its title names the screen's environment), without the Terminal.Gui views.
    /// </summary>
    private sealed class SqlTab : TuiScreenBase
    {
        public SqlTab(InteractiveSession session, string? environmentUrl, string? environmentDisplayName, string? profileName)
            : base(session, environmentUrl, profileName)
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
}
