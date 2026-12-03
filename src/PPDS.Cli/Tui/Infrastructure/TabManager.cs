using PPDS.Auth.Profiles;
using PPDS.Cli.Tui.Screens;
using PPDS.Cli.Tui.Testing;
using PPDS.Cli.Tui.Testing.States;

namespace PPDS.Cli.Tui.Infrastructure;

/// <summary>
/// Manages tab lifecycle: add, close, switch, and cycle through tabs.
/// Each tab owns a screen instance bound to a specific environment.
/// </summary>
internal sealed class TabManager : ITuiStateCapture<TabManagerState>, IDisposable
{
    private readonly List<TabInfo> _tabs = new();
    private readonly ITuiThemeService _themeService;
    private int _activeIndex = -1;

    /// <summary>Raised when a tab is added or removed.</summary>
    public event Action? TabsChanged;

    /// <summary>Raised when the active tab changes.</summary>
    public event Action? ActiveTabChanged;

    public int TabCount => _tabs.Count;
    public int ActiveIndex => _activeIndex;
    public TabInfo? ActiveTab => _activeIndex >= 0 && _activeIndex < _tabs.Count
        ? _tabs[_activeIndex]
        : null;

    public IReadOnlyList<TabInfo> Tabs => _tabs.AsReadOnly();

    public TabManager(ITuiThemeService themeService)
    {
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
    }

    /// <summary>
    /// Adds a new tab and makes it active.
    /// </summary>
    public void AddTab(
        ITuiScreen screen,
        string? environmentUrl,
        string? environmentDisplayName = null,
        string? profileName = null,
        string? profileIdentity = null)
    {
        var envType = _themeService.DetectEnvironmentType(environmentUrl);
        var envColor = _themeService.GetResolvedColor(environmentUrl);
        var tab = new TabInfo(screen, environmentUrl, environmentDisplayName, envType, envColor, profileName, profileIdentity);
        _tabs.Add(tab);
        _activeIndex = _tabs.Count - 1;

        TabsChanged?.Invoke();
        ActiveTabChanged?.Invoke();
    }

    /// <summary>
    /// Adds a tab for the screen and makes it active. The tab shows the screen's own environment, profile and the
    /// identity of that profile (#1824); a screen that is not a <see cref="TuiScreenBase"/> shows the session's.
    /// Every way of opening a tab goes through here.
    /// </summary>
    public void AddScreen(ITuiScreen screen, InteractiveSession session)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(session);

        if (screen is TuiScreenBase screenBase)
        {
            AddTab(
                screen,
                screenBase.EnvironmentUrl,
                screenBase.EnvironmentDisplayName,
                screenBase.ProfileName,
                screenBase.ProfileIdentityDisplay);
            return;
        }

        var profile = session.DefaultProfile;
        AddTab(screen, session.CurrentEnvironmentUrl, session.CurrentEnvironmentDisplayName, profile.Name, profile.IdentityDisplay);
    }

    /// <summary>
    /// Shows the active tab's profile, identity and environment in the status bar. The shell calls this whenever the
    /// active tab changes.
    /// </summary>
    public void ShowActiveTabIn(InteractiveSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var tab = ActiveTab;
        if (tab == null)
            return;

        session.UpdateDisplayedProfile(tab.ProfileName, tab.ProfileIdentity);
        session.UpdateDisplayedEnvironment(tab.EnvironmentUrl, tab.EnvironmentDisplayName);
    }

    /// <summary>
    /// The index of the tab showing the screen, or -1.
    /// </summary>
    public int IndexOf(ITuiScreen screen)
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (ReferenceEquals(_tabs[i].Screen, screen))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Closes the tab at the given index and disposes its screen.
    /// </summary>
    public void CloseTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;

        var tab = _tabs[index];
        _tabs.RemoveAt(index);
        tab.Screen.Dispose();

        if (_tabs.Count == 0)
        {
            _activeIndex = -1;
        }
        else if (_activeIndex >= _tabs.Count)
        {
            _activeIndex = _tabs.Count - 1;
        }
        else if (_activeIndex > index)
        {
            _activeIndex--;
        }

        TabsChanged?.Invoke();
        ActiveTabChanged?.Invoke();
    }

    /// <summary>
    /// Activates the tab at the given index.
    /// </summary>
    public void ActivateTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;
        if (index == _activeIndex) return;

        _activeIndex = index;
        ActiveTabChanged?.Invoke();
    }

    /// <summary>Cycles to the next tab (wraps around).</summary>
    public void ActivateNext()
    {
        if (_tabs.Count <= 1) return;
        _activeIndex = (_activeIndex + 1) % _tabs.Count;
        ActiveTabChanged?.Invoke();
    }

    /// <summary>
    /// Finds the index of the first tab bound to the given environment URL.
    /// Returns -1 if no tab matches.
    /// </summary>
    public int FindTabByEnvironment(string? environmentUrl)
    {
        if (environmentUrl == null) return -1;

        for (int i = 0; i < _tabs.Count; i++)
        {
            if (string.Equals(_tabs[i].EnvironmentUrl, environmentUrl, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>Cycles to the previous tab (wraps around).</summary>
    public void ActivatePrevious()
    {
        if (_tabs.Count <= 1) return;
        _activeIndex = (_activeIndex - 1 + _tabs.Count) % _tabs.Count;
        ActiveTabChanged?.Invoke();
    }

    /// <summary>
    /// Refreshes environment colors for all tabs from the theme service.
    /// Call when environment configuration changes.
    /// </summary>
    public void RefreshTabColors()
    {
        bool changed = false;
        for (int i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            var newColor = _themeService.GetResolvedColor(tab.EnvironmentUrl);
            var newType = _themeService.DetectEnvironmentType(tab.EnvironmentUrl);

            if (tab.EnvironmentColor != newColor || tab.EnvironmentType != newType)
            {
                _tabs[i] = tab with { EnvironmentColor = newColor, EnvironmentType = newType };
                changed = true;
            }
        }

        if (changed)
            TabsChanged?.Invoke();
    }

    /// <inheritdoc />
    public TabManagerState CaptureState()
    {
        var tabs = _tabs.Select((t, i) => new TabSummary(
            ScreenType: t.Screen.GetType().Name,
            Title: t.Screen.Title,
            EnvironmentUrl: t.EnvironmentUrl,
            EnvironmentType: t.EnvironmentType,
            EnvironmentColor: t.EnvironmentColor,
            IsActive: i == _activeIndex,
            ProfileName: t.ProfileName
        )).ToList();

        return new TabManagerState(
            TabCount: _tabs.Count,
            ActiveIndex: _activeIndex,
            Tabs: tabs);
    }

    public void Dispose()
    {
        foreach (var tab in _tabs)
        {
            try { tab.Screen.Dispose(); }
            catch { /* continue */ }
        }
        _tabs.Clear();
        _activeIndex = -1;
    }
}

/// <summary>
/// Information about a single tab.
/// </summary>
internal sealed record TabInfo(
    ITuiScreen Screen,
    string? EnvironmentUrl,
    string? EnvironmentDisplayName,
    EnvironmentType EnvironmentType,
    EnvironmentColor EnvironmentColor,
    string? ProfileName,
    string? ProfileIdentity);
