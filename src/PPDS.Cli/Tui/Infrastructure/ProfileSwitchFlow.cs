using PPDS.Cli.Services.Profile;
using PPDS.Cli.Tui.Screens;

namespace PPDS.Cli.Tui.Infrastructure;

/// <summary>
/// What choosing a profile in the profile selector did with the tabs.
/// </summary>
internal enum ProfileSwitchAction
{
    /// <summary>No tab was open: the profile became the session default and the status bar shows it.</summary>
    NoTabs,

    /// <summary>The profile has no environment: the tabs stayed as they were; new tabs use the profile.</summary>
    KeepTabs,

    /// <summary>A tab signed in as the profile's account on its environment was open and was activated.</summary>
    ActivateTab,

    /// <summary>A new tab was opened for the profile and its environment.</summary>
    OpenTab,
}

/// <summary>
/// Choosing a profile in the profile selector, without Terminal.Gui: <c>TuiShell</c> runs this, and so do the tests.
/// An open tab never changes its profile or environment, so what a tab shows is what its queries and writes run on,
/// also while a query is running (#1824). The chosen profile becomes the session default and gets a tab of its own.
/// </summary>
internal static class ProfileSwitchFlow
{
    /// <summary>
    /// Makes the profile the session default, then activates the open tab that signs in as the profile's account on
    /// its environment, or opens one through <paramref name="openTab"/>.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="tabs">The tabs. Read on the calling thread (the UI thread) before the first await.</param>
    /// <param name="profile">The chosen profile, as the profile selector returns it.</param>
    /// <param name="runOnUiThread">Runs an action on the UI thread.</param>
    /// <param name="openTab">Opens a tab for the profile and its environment (on the UI thread).</param>
    /// <param name="showMessage">Shows a status-line message (on the UI thread).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What was done, or null when <paramref name="runOnUiThread"/> had not run the action by the time it returned.</returns>
    public static async Task<ProfileSwitchAction?> RunAsync(
        InteractiveSession session,
        TabManager tabs,
        ProfileSummary profile,
        Action<Action> runOnUiThread,
        Action<ProfileSummary> openTab,
        Action<string> showMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tabs);
        ArgumentNullException.ThrowIfNull(profile);

        // While a tab is open the status bar keeps showing the active tab's profile and environment; it shows the
        // chosen profile once that profile's tab is active.
        var openScreens = tabs.Tabs
            .Where(t => profile.EnvironmentUrl != null
                && string.Equals(t.EnvironmentUrl, profile.EnvironmentUrl, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Screen)
            .ToList();
        var tabsOpen = tabs.TabCount > 0;

        await session.SetActiveProfileAsync(
            profile.DisplayIdentifier,
            profile.EnvironmentUrl,
            profile.EnvironmentName,
            updateDisplay: !tabsOpen,
            cancellationToken).ConfigureAwait(false);

        // Match tabs to the profile by the account they sign in as, never by the name or display text: the selector
        // returns "[1] dev" where a tab may hold "dev", and a re-created "dev" is another account than a tab bound to
        // the deleted one.
        ITuiScreen? match = null;
        var chosen = await session.GetProfileIdentityAsync(new ProfileBinding(profile.DisplayIdentifier), cancellationToken)
            .ConfigureAwait(false);
        if (chosen != null)
        {
            foreach (var screen in openScreens)
            {
                if (screen is not TuiScreenBase screenBase)
                    continue;

                var identity = await session.GetProfileIdentityAsync(screenBase.ProfileBinding, cancellationToken)
                    .ConfigureAwait(false);
                if (string.Equals(identity, chosen, StringComparison.Ordinal))
                {
                    match = screen;
                    break;
                }
            }
        }

        ProfileSwitchAction? done = null;
        runOnUiThread(() =>
        {
            int index;
            if (tabs.TabCount == 0)
            {
                // All tabs may have closed meanwhile: show the session default.
                session.UpdateDisplayedProfile(profile.DisplayIdentifier, profile.Identity);
                if (profile.EnvironmentUrl != null)
                    session.UpdateDisplayedEnvironment(profile.EnvironmentUrl, profile.EnvironmentName);
                done = ProfileSwitchAction.NoTabs;
            }
            else if (profile.EnvironmentUrl == null)
            {
                showMessage($"Profile {profile.DisplayIdentifier} has no environment, so no tab was opened: new tabs (Ctrl+T) will use it. Open tabs keep their profile.");
                done = ProfileSwitchAction.KeepTabs;
            }
            else if (match != null && (index = tabs.IndexOf(match)) >= 0)
            {
                tabs.ActivateTab(index);
                done = ProfileSwitchAction.ActivateTab;
            }
            else
            {
                openTab(profile);
                done = ProfileSwitchAction.OpenTab;
            }
        });

        return done;
    }
}
