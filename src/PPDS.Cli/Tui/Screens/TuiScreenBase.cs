using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Tui.Infrastructure;
using Terminal.Gui;

namespace PPDS.Cli.Tui.Screens;

/// <summary>
/// Abstract base class for TUI screens, providing common lifecycle management.
/// All new screens should inherit from this class.
/// </summary>
/// <remarks>
/// Provides:
/// <list type="bullet">
/// <item>Content View setup with Dim.Fill()</item>
/// <item>Session and ErrorService references</item>
/// <item>Hotkey registration with automatic cleanup</item>
/// <item>Per-screen CancellationToken (fires on Dispose)</item>
/// <item>Environment URL binding</item>
/// <item>Standard Dispose pattern</item>
/// </list>
/// </remarks>
internal abstract class TuiScreenBase : ITuiScreen
{
    protected readonly InteractiveSession Session;
    protected readonly ITuiErrorService ErrorService;
    private readonly List<IDisposable> _hotkeyRegistrations = new();
    private readonly CancellationTokenSource _screenCts = new();
    private bool _disposed;

    /// <inheritdoc />
    public View Content { get; }

    /// <inheritdoc />
    public abstract string Title { get; }

    /// <inheritdoc />
    public virtual MenuBarItem[]? ScreenMenuItems => null;

    /// <inheritdoc />
    public virtual Action? ExportAction => null;

    /// <inheritdoc />
    public virtual bool HasUnsavedWork => false;

    /// <inheritdoc />
    public event Action? CloseRequested;

    /// <inheritdoc />
    public event Action? MenuStateChanged;

    /// <summary>
    /// The environment URL this screen is bound to.
    /// Screens can operate independently on different environments.
    /// Fixed for the life of the screen: what a tab shows is what it runs on (#1824).
    /// </summary>
    public string? EnvironmentUrl { get; }

    /// <summary>
    /// The display name of the environment this screen is bound to.
    /// Captured at construction time so it stays stable across session environment changes.
    /// </summary>
    public string? EnvironmentDisplayName { get; protected init; }

    /// <summary>
    /// The profile name this screen is bound to.
    /// Each tab can independently target a different profile.
    /// Fixed for the life of the screen; choosing another profile opens another tab (#1824).
    /// </summary>
    public string? ProfileName => ProfileBinding.ProfileName;

    /// <summary>
    /// The binding of this screen's profile to that profile's sign-in identity when the screen was created, so the
    /// screen never works as another account that has since been given the same profile name (#1825, #1824).
    /// </summary>
    internal ProfileBinding ProfileBinding { get; }

    /// <summary>
    /// The identity (username or app ID) of the profile this screen is bound to, as its tab and the status bar show
    /// it; null when unknown. Captured with the profile, so it never names another profile's account (#1824).
    /// </summary>
    public string? ProfileIdentityDisplay { get; }

    /// <summary>
    /// Cancellation token that fires when the screen is closed or disposed.
    /// Use this instead of CancellationToken.None for all async operations.
    /// </summary>
    protected CancellationToken ScreenCancellation => _screenCts.Token;

    /// <param name="session">The interactive session.</param>
    /// <param name="environmentUrl">The environment to bind to (null for the session's current environment).</param>
    /// <param name="profile">The profile to bind to, with the identity to show for it (null for the session's
    /// default profile).</param>
    protected TuiScreenBase(InteractiveSession session, string? environmentUrl = null, TabProfile? profile = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        ErrorService = session.GetErrorService();
        EnvironmentUrl = environmentUrl ?? session.CurrentEnvironmentUrl;
        EnvironmentDisplayName = session.CurrentEnvironmentDisplayName;
        profile ??= session.DefaultProfile;
        ProfileBinding = ProfileBinding.ForTab(profile);
        ProfileIdentityDisplay = profile.IdentityDisplay;

        Content = new View
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ColorScheme = TuiColorPalette.Default
        };
    }

    /// <summary>
    /// Gets the service provider for this screen's profile and environment.
    /// </summary>
    protected Task<ServiceProvider> GetProviderAsync(CancellationToken ct)
    {
        if (EnvironmentUrl is null)
            throw new InvalidOperationException("Cannot get service provider: screen has no bound environment.");
        return Session.GetServiceProviderAsync(EnvironmentUrl, ProfileBinding, ct);
    }

    /// <summary>
    /// Gets the SQL query service for this screen's profile and environment.
    /// </summary>
    protected Task<ISqlQueryService> GetSqlServiceAsync(CancellationToken ct)
    {
        if (EnvironmentUrl is null)
            throw new InvalidOperationException("Cannot get SQL query service: screen has no bound environment.");
        return Session.GetSqlQueryServiceAsync(EnvironmentUrl, ProfileBinding, ct);
    }

    /// <inheritdoc />
    public void OnActivated(IHotkeyRegistry hotkeyRegistry)
    {
        RegisterHotkeys(hotkeyRegistry);
    }

    /// <inheritdoc />
    public void OnDeactivating()
    {
        foreach (var reg in _hotkeyRegistrations)
        {
            reg.Dispose();
        }
        _hotkeyRegistrations.Clear();
    }

    /// <summary>
    /// Override to register screen-scope hotkeys. Called during OnActivated.
    /// Use <see cref="RegisterHotkey"/> to auto-track registrations for cleanup.
    /// </summary>
    protected abstract void RegisterHotkeys(IHotkeyRegistry registry);

    /// <summary>
    /// Registers a screen-scope hotkey and tracks the registration for automatic cleanup.
    /// </summary>
    protected void RegisterHotkey(IHotkeyRegistry registry, Key key, string description, Action handler)
    {
        _hotkeyRegistrations.Add(
            registry.Register(key, HotkeyScope.Screen, description, handler, owner: this));
    }

    /// <summary>
    /// Raises the <see cref="CloseRequested"/> event.
    /// </summary>
    protected void RequestClose() => CloseRequested?.Invoke();

    /// <summary>
    /// Raises the <see cref="MenuStateChanged"/> event.
    /// </summary>
    protected void NotifyMenuChanged() => MenuStateChanged?.Invoke();

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _screenCts.Cancel();
        _screenCts.Dispose();
        OnDeactivating();
        OnDispose();
        Content.Dispose();
    }

    /// <summary>
    /// Override for screen-specific cleanup. Called during Dispose after cancellation and hotkey cleanup.
    /// </summary>
    protected virtual void OnDispose() { }
}
