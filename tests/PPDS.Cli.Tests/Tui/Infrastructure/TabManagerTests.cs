using System.IO;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using PPDS.Cli.Tui.Infrastructure;
using PPDS.Cli.Tui.Screens;
using Terminal.Gui;
using Xunit;

namespace PPDS.Cli.Tests.Tui.Infrastructure;

[Trait("Category", "TuiUnit")]
public sealed class TabManagerTests : IDisposable
{
    private readonly TempProfileStore _tempStore;
    private readonly InteractiveSession _session;
    private readonly TabManager _manager;

    public TabManagerTests()
    {
        _tempStore = new TempProfileStore();
        _session = new InteractiveSession(null, _tempStore.Store, new EnvironmentConfigStore(), new TuiStateStore(Path.GetTempFileName()), new MockServiceProviderFactory());
        _manager = new TabManager(new TuiThemeService());
    }

    public void Dispose()
    {
        _manager.Dispose();
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _tempStore.Dispose();
    }

    [Fact]
    public void Initial_NoTabs()
    {
        Assert.Equal(0, _manager.TabCount);
        Assert.Null(_manager.ActiveTab);
        Assert.Equal(-1, _manager.ActiveIndex);
    }

    [Fact]
    public void AddTab_SetsAsActive()
    {
        var screen = new StubScreen(_session);
        _manager.AddTab(screen, "https://dev.crm.dynamics.com", "DEV");

        Assert.Equal(1, _manager.TabCount);
        Assert.Equal(0, _manager.ActiveIndex);
        Assert.Same(screen, _manager.ActiveTab?.Screen);
    }

    [Fact]
    public void AddTab_MultipleTabs_LastIsActive()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");

        Assert.Equal(2, _manager.TabCount);
        Assert.Equal(1, _manager.ActiveIndex);
    }

    [Fact]
    public void ActivateTab_SwitchesActive()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");

        _manager.ActivateTab(0);

        Assert.Equal(0, _manager.ActiveIndex);
    }

    [Fact]
    public void CloseTab_RemovesAndActivatesAdjacent()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://qa.crm4.dynamics.com", "QA", "TestProfile");

        _manager.ActivateTab(1); // PROD active
        _manager.CloseTab(1);    // Close PROD

        Assert.Equal(2, _manager.TabCount);
        // Should activate the tab that took index 1's place (QA)
        Assert.Equal(1, _manager.ActiveIndex);
    }

    [Fact]
    public void CloseTab_LastTab_ActivatesPrevious()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");

        _manager.ActivateTab(1); // PROD active
        _manager.CloseTab(1);    // Close last tab

        Assert.Equal(1, _manager.TabCount);
        Assert.Equal(0, _manager.ActiveIndex); // Falls back to DEV
    }

    [Fact]
    public void CloseTab_OnlyTab_NoActive()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.CloseTab(0);

        Assert.Equal(0, _manager.TabCount);
        Assert.Equal(-1, _manager.ActiveIndex);
        Assert.Null(_manager.ActiveTab);
    }

    [Fact]
    public void CloseTab_DisposesScreen()
    {
        var screen = new StubScreen(_session);
        _manager.AddTab(screen, "https://dev.crm.dynamics.com", "DEV");

        _manager.CloseTab(0);

        Assert.True(screen.IsDisposed);
    }

    [Fact]
    public void ActivateNext_Cycles()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://qa.crm4.dynamics.com", "QA", "TestProfile");
        _manager.ActivateTab(0);

        _manager.ActivateNext();
        Assert.Equal(1, _manager.ActiveIndex);

        _manager.ActivateNext();
        Assert.Equal(2, _manager.ActiveIndex);

        _manager.ActivateNext(); // Wraps
        Assert.Equal(0, _manager.ActiveIndex);
    }

    [Fact]
    public void ActivatePrevious_Cycles()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");
        _manager.ActivateTab(0);

        _manager.ActivatePrevious(); // Wraps
        Assert.Equal(1, _manager.ActiveIndex);
    }

    [Fact]
    public void TabsChanged_FiresOnAddAndClose()
    {
        var count = 0;
        _manager.TabsChanged += () => count++;

        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.CloseTab(0);

        Assert.Equal(2, count);
    }

    [Fact]
    public void ActiveTabChanged_FiresOnSwitch()
    {
        var count = 0;
        _manager.ActiveTabChanged += () => count++;

        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");
        _manager.ActivateTab(0);

        Assert.True(count >= 3); // Add activates + explicit switch
    }

    [Fact]
    public void CaptureState_ReflectsTabs()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");

        var state = _manager.CaptureState();

        Assert.Equal(2, state.TabCount);
        Assert.Equal(1, state.ActiveIndex);
        Assert.Equal(2, state.Tabs.Count);
        Assert.Equal("https://dev.crm.dynamics.com", state.Tabs[0].EnvironmentUrl);
        Assert.Equal("https://prod.crm.dynamics.com", state.Tabs[1].EnvironmentUrl);
        Assert.False(state.Tabs[0].IsActive);
        Assert.True(state.Tabs[1].IsActive);
    }

    [Fact]
    public void FindTabByEnvironment_ReturnsIndex_WhenTabExists()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "TestProfile");

        Assert.Equal(0, _manager.FindTabByEnvironment("https://dev.crm.dynamics.com"));
        Assert.Equal(1, _manager.FindTabByEnvironment("https://prod.crm.dynamics.com"));
    }

    [Fact]
    public void FindTabByEnvironment_CaseInsensitive()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");

        Assert.Equal(0, _manager.FindTabByEnvironment("https://DEV.CRM.DYNAMICS.COM"));
    }

    [Fact]
    public void FindTabByEnvironment_ReturnsNegativeOne_WhenNotFound()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");

        Assert.Equal(-1, _manager.FindTabByEnvironment("https://prod.crm.dynamics.com"));
    }

    [Fact]
    public void FindTabByEnvironment_ReturnsNegativeOne_WhenNull()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "TestProfile");

        Assert.Equal(-1, _manager.FindTabByEnvironment(null));
    }

    [Fact]
    public void RefreshTabColors_UpdatesChangedColors()
    {
        var themeService = new ConfigurableThemeService();
        using var manager = new TabManager(themeService);

        manager.AddTab(new StubScreen(_session), "https://org.crm.dynamics.com", "ORG", "TestProfile");
        Assert.Equal(EnvironmentColor.Green, manager.Tabs[0].EnvironmentColor);

        // Change what the theme service returns
        themeService.NextColor = EnvironmentColor.Red;
        themeService.NextType = EnvironmentType.Production;
        manager.RefreshTabColors();

        Assert.Equal(EnvironmentColor.Red, manager.Tabs[0].EnvironmentColor);
        Assert.Equal(EnvironmentType.Production, manager.Tabs[0].EnvironmentType);
    }

    [Fact]
    public void RefreshTabColors_FiresTabsChanged_WhenColorsDiffer()
    {
        var themeService = new ConfigurableThemeService();
        using var manager = new TabManager(themeService);
        manager.AddTab(new StubScreen(_session), "https://org.crm.dynamics.com", "ORG", "TestProfile");

        var fired = false;
        manager.TabsChanged += () => fired = true;

        themeService.NextColor = EnvironmentColor.Red;
        manager.RefreshTabColors();

        Assert.True(fired);
    }

    [Fact]
    public void RefreshTabColors_DoesNotFire_WhenColorsUnchanged()
    {
        var themeService = new ConfigurableThemeService();
        using var manager = new TabManager(themeService);
        manager.AddTab(new StubScreen(_session), "https://org.crm.dynamics.com", "ORG", "TestProfile");

        var fired = false;
        manager.TabsChanged += () => fired = true;

        // Same color — should not fire
        manager.RefreshTabColors();

        Assert.False(fired);
    }

    [Fact]
    public void RefreshTabColors_NoTabs_NoErrors()
    {
        _manager.RefreshTabColors(); // Should not throw
    }

    [Fact]
    public void AddTab_StoresProfileName()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "DevProfile", "josh@contoso.com");

        Assert.Equal("DevProfile", _manager.ActiveTab?.ProfileName);
        Assert.Equal("josh@contoso.com", _manager.ActiveTab?.ProfileIdentity);
    }

    [Fact]
    public void AddTab_DifferentProfiles_IndependentTabs()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "ProfileA", "user-a@contoso.com");
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "ProfileB", "user-b@contoso.com");

        Assert.Equal("ProfileB", _manager.Tabs[1].ProfileName);
        Assert.Equal("ProfileA", _manager.Tabs[0].ProfileName);
    }

    // #1824: choosing a profile never changes an open tab's profile or environment; the profile gets a tab of its own.

    [Fact]
    public void PlanProfileSwitch_NoTabs_ChangesNothingButTheDefault()
    {
        Assert.Equal(ProfileSwitchAction.NoTabs, _manager.PlanProfileSwitch("ProfileB", "https://prod.crm.dynamics.com").Action);
    }

    [Fact]
    public void PlanProfileSwitch_ToAnotherProfile_OpensATab_AndLeavesTheOpenTabAsItWas()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "ProfileA", "a@contoso.com");
        var before = _manager.Tabs[0];
        var changes = 0;
        _manager.TabsChanged += () => changes++;
        _manager.ActiveTabChanged += () => changes++;

        var plan = _manager.PlanProfileSwitch("ProfileB", "https://prod.crm.dynamics.com");

        Assert.Equal(ProfileSwitchAction.OpenTab, plan.Action);
        Assert.Equal(before, _manager.Tabs[0]);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void PlanProfileSwitch_SameEnvironment_OtherProfile_OpensATab()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "ProfileA");

        Assert.Equal(ProfileSwitchAction.OpenTab, _manager.PlanProfileSwitch("ProfileB", "https://dev.crm.dynamics.com").Action);
    }

    [Fact]
    public void PlanProfileSwitch_ATabForTheProfileAndEnvironmentIsOpen_ActivatesIt()
    {
        _manager.AddTab(new StubScreen(_session), "https://prod.crm.dynamics.com", "PROD", "ProfileB");
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "ProfileA");

        var plan = _manager.PlanProfileSwitch("ProfileB", "https://PROD.crm.dynamics.com");

        Assert.Equal(ProfileSwitchAction.ActivateTab, plan.Action);
        Assert.Equal(0, plan.TabIndex);
    }

    [Fact]
    public void PlanProfileSwitch_ProfileWithoutEnvironment_KeepsTheTabs()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "ProfileA");

        Assert.Equal(ProfileSwitchAction.KeepTabs, _manager.PlanProfileSwitch("ProfileB", null).Action);
        Assert.Equal("https://dev.crm.dynamics.com", _manager.Tabs[0].EnvironmentUrl);
        Assert.Equal("ProfileA", _manager.Tabs[0].ProfileName);
    }

    [Fact]
    public void CaptureState_IncludesProfileName()
    {
        _manager.AddTab(new StubScreen(_session), "https://dev.crm.dynamics.com", "DEV", "MyProfile");

        var state = _manager.CaptureState();

        Assert.Equal("MyProfile", state.Tabs[0].ProfileName);
    }

    private sealed class StubScreen : TuiScreenBase
    {
        public override string Title => "Stub";
        public bool IsDisposed { get; private set; }

        public StubScreen(InteractiveSession session)
            : base(session) { }

        protected override void RegisterHotkeys(IHotkeyRegistry registry) { }

        protected override void OnDispose()
        {
            IsDisposed = true;
        }
    }

    /// <summary>
    /// Theme service stub that allows controlling return values for testing.
    /// </summary>
    private sealed class ConfigurableThemeService : ITuiThemeService
    {
        public EnvironmentColor NextColor { get; set; } = EnvironmentColor.Green;
        public EnvironmentType NextType { get; set; } = EnvironmentType.Development;

        public EnvironmentType DetectEnvironmentType(string? environmentUrl) => NextType;
        public EnvironmentColor GetResolvedColor(string? environmentUrl) => NextColor;
        public string GetEnvironmentLabelForUrl(string? environmentUrl) => "";
        public string GetEnvironmentLabel(EnvironmentType envType) => "";
        public ColorScheme GetStatusBarScheme(EnvironmentType envType) => TuiColorPalette.Default;
        public ColorScheme GetStatusBarSchemeForUrl(string? environmentUrl) => TuiColorPalette.Default;
        public ColorScheme GetDefaultScheme() => TuiColorPalette.Default;
        public ColorScheme GetErrorScheme() => TuiColorPalette.Default;
        public ColorScheme GetSuccessScheme() => TuiColorPalette.Default;
    }
}
