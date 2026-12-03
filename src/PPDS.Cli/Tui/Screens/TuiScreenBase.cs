using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Services.Query;
using PPDS.Cli.Tui.Dialogs;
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
    /// </summary>
    public string? EnvironmentUrl { get; internal set; }

    /// <summary>
    /// The display name of the environment this screen is bound to.
    /// Captured at construction time so it stays stable across session environment changes.
    /// </summary>
    public string? EnvironmentDisplayName { get; internal set; }

    /// <summary>
    /// The profile name this screen is bound to.
    /// Each tab can independently target a different profile.
    /// Setting it starts a new binding, bound to the profile's sign-in identity at the next connection.
    /// </summary>
    public string? ProfileName
    {
        get => ProfileBinding.ProfileName;
        internal set => ProfileBinding = new ProfileBinding(value);
    }

    /// <summary>
    /// The binding of this screen's profile to the sign-in identity of its first connection, so the screen never
    /// goes on working as another account that has since been given the same profile name (#1825).
    /// </summary>
    internal ProfileBinding ProfileBinding { get; private set; } = new(null);

    /// <summary>
    /// Cancellation token that fires when the screen is closed or disposed.
    /// Use this instead of CancellationToken.None for all async operations.
    /// </summary>
    protected CancellationToken ScreenCancellation => _screenCts.Token;

    /// <summary>
    /// True once the screen is closing: its cancellation has fired. Safe to read after Dispose, unlike
    /// <see cref="ScreenCancellation"/>.
    /// </summary>
    protected bool IsScreenClosing => _screenCts.IsCancellationRequested;

    protected TuiScreenBase(InteractiveSession session, string? environmentUrl = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        ErrorService = session.GetErrorService();
        EnvironmentUrl = environmentUrl ?? session.CurrentEnvironmentUrl;
        EnvironmentDisplayName = session.CurrentEnvironmentDisplayName;
        ProfileName = session.DefaultProfileName;
        WriteConfirmationPrompt = new TerminalWriteConfirmationPrompt(session);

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

    /// <summary>
    /// Shows write confirmations. The terminal prompt by default; tests replace it.
    /// </summary>
    internal IWriteConfirmationPrompt WriteConfirmationPrompt { get; set; }

    /// <summary>
    /// Asks the user to confirm a write to this screen's environment (#1733). The dialog names the environment, the
    /// profile and the environment's protection; Cancel is the default; an environment whose protection is Production or
    /// Test, or that has no saved type, needs the acknowledgement ticked. Returns cancelled when the screen has no
    /// environment.
    /// </summary>
    /// <param name="title">Dialog title.</param>
    /// <param name="summary">What will change, in one sentence.</param>
    /// <param name="confirmLabel">Label of the button that performs the write.</param>
    /// <param name="details">Further lines: counts, the statement, what is or is not removed.</param>
    /// <param name="optionLabel">An extra choice that widens the write (a cascade), off by default.</param>
    protected Task<WriteConfirmationResult> ConfirmWriteAsync(
        string title,
        string summary,
        string confirmLabel,
        IReadOnlyList<string>? details = null,
        string? optionLabel = null)
        => ConfirmWriteToAsync(
            EnvironmentUrl,
            EnvironmentDisplayName,
            ProfileName ?? Session.DefaultProfileName,
            title,
            summary,
            confirmLabel,
            details,
            optionLabel);

    /// <summary>
    /// Asks the user to confirm a write to the given environment and profile, for a write whose target is not the
    /// screen's current one (the SQL presenter keeps the environment it was created with). The same dialog as
    /// <see cref="ConfirmWriteAsync"/>.
    /// </summary>
    /// <param name="environmentUrl">The environment the write goes to.</param>
    /// <param name="environmentName">Its display name, or null to use the saved label.</param>
    /// <param name="profileName">The profile the write runs as.</param>
    /// <param name="title">Dialog title.</param>
    /// <param name="summary">What will change, in one sentence.</param>
    /// <param name="confirmLabel">Label of the button that performs the write.</param>
    /// <param name="details">Further lines.</param>
    /// <param name="optionLabel">An extra choice that widens the write, off by default.</param>
    protected async Task<WriteConfirmationResult> ConfirmWriteToAsync(
        string? environmentUrl,
        string? environmentName,
        string? profileName,
        string title,
        string summary,
        string confirmLabel,
        IReadOnlyList<string>? details = null,
        string? optionLabel = null)
    {
        if (environmentUrl is null || IsScreenClosing)
            return WriteConfirmationResult.Cancelled;

        var target = await WriteTarget.ResolveAsync(
            Session.EnvironmentConfigService,
            environmentUrl,
            environmentName,
            profileName,
            ScreenCancellation);

        return await WriteConfirmationPrompt.AskAsync(
            new WriteConfirmationRequest(title, summary, target, confirmLabel, details, optionLabel));
    }

    /// <summary>
    /// Reports a confirmed write that was cancelled because its tab closed, to the session's error service, which
    /// outlives the tab (#1733). Once a request was sent some of it may already be in the environment; before that,
    /// nothing was sent.
    /// </summary>
    /// <param name="operation">What was running, for example "Import" or "Unregister of step 'X'".</param>
    /// <param name="requestSent">Whether any request for the write had been sent.</param>
    protected void ReportWriteInterrupted(string operation, bool requestSent)
    {
        if (!requestSent)
        {
            ErrorService.ReportError(
                $"{operation} was cancelled because its tab closed; nothing was sent.",
                context: "Write.Interrupted");
            return;
        }

        var where = EnvironmentDisplayName ?? EnvironmentUrl ?? "the environment";
        ErrorService.ReportError(
            $"{operation} was interrupted because its tab closed. Part of it may already have been applied to " +
            $"{where}; check the environment before running it again.",
            context: "Write.Interrupted");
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
