using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PPDS.Auth.Credentials;
using PPDS.Auth.Pooling;
using PPDS.Auth.Profiles;
using PPDS.Auth;
using PPDS.Cli.Services;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// Shared context for all MCP tools: the session's profile, target and services.
/// </summary>
/// <remarks>
/// This class encapsulates the common operations needed by MCP tools:
/// - Loading and validating the active profile
/// - Creating service providers with full DI for service access
/// </remarks>
public sealed partial class McpToolContext : IDisposable
{
    private readonly ProfileStore _profileStore;
    private readonly ISecureCredentialStore _credentialStore;
    private readonly ILoggerFactory _loggerFactory;
    private readonly McpSessionOptions _sessionOptions;
    private AuthProfile? _lockedProfile;
    private string? _currentEnvironmentUrl;
    private EnvironmentInfo? _currentEnvironment;
    // Why the session has no profile: every tool that needs one reports it.
    private (string Code, string Message)? _startupError;
    private bool _initialized;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    // A protocol-test seam: production always creates the real provider from captured connection sources.
    internal Func<ResolvedConnectionInfo, IEnvironmentConfirmationContext, ServiceProvider>? ServiceProviderFactory { get; init; }

    /// <summary>Replaces the connection pool in tests that check which connection a provider would use.</summary>
    internal Func<IConnectionSource[], IDataverseConnectionPool>? PoolFactory { get; init; }
    private readonly SemaphoreSlim _lockGate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolContext"/> class.
    /// </summary>
    /// <param name="profileStore">The profile store for loading/saving auth profiles.</param>
    /// <param name="credentialStore">The secure credential store.</param>
    /// <param name="sessionOptions">Session configuration options.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public McpToolContext(
        ProfileStore profileStore,
        ISecureCredentialStore credentialStore,
        McpSessionOptions sessionOptions,
        ILoggerFactory? loggerFactory = null)
    {
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        ArgumentNullException.ThrowIfNull(sessionOptions);
        _sessionOptions = new McpSessionOptions { Profile = sessionOptions.Profile, Environment = sessionOptions.Environment,
            AllowedEnvironments = [.. sessionOptions.AllowedEnvironments] };
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    /// <summary>The overridden environment URL, if specified via --environment.</summary>
    public string? EnvironmentUrlOverride => _currentEnvironmentUrl ?? _sessionOptions.Environment;

    /// <summary>
    /// Validates whether switching to the given environment URL is allowed.
    /// </summary>
    /// <exception cref="PpdsException">If the environment is not in the allowlist.</exception>
    public void ValidateEnvironmentSwitch(string environmentUrl)
    {
        if (!_sessionOptions.IsEnvironmentAllowed(environmentUrl))
        {
            throw new PpdsException(ErrorCodes.Operation.NotSupported,
                $"This session may not switch to '{environmentUrl}'; nothing was changed. {DescribeAllowedEnvironments()} " +
                $"To allow it, the person who set up this server adds --allowed-env {environmentUrl} to its arguments and restarts it.");
        }
    }

    /// <summary>Says which environments ppds_env_select accepts besides the one the session started with.</summary>
    internal string DescribeAllowedEnvironments()
        => _sessionOptions.AllowedEnvironments.Count == 0
            ? "The server was started without --allowed-env, so the session stays on the environment it started with."
            : $"It may switch to: {string.Join(", ", _sessionOptions.AllowedEnvironments)}. Give ppds_env_select the full URL.";

    /// <summary>
    /// Gets the active authentication profile.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The active profile.</returns>
    /// <exception cref="PpdsException">Thrown if the session started without a profile.</exception>
    public async Task<AuthProfile> GetActiveProfileAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _lockGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lockedProfile is null)
                throw NoProfile();
            return CaptureProfile();
        }
        finally { _lockGate.Release(); }
    }

    /// <summary>Captures defaults before the MCP host accepts requests. Missing auth remains a useful tool error.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _lockGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            ProfileCollection collection;
            try
            {
                collection = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ProfileStoreException ex)
            {
                // The profiles file cannot be read (#2001): the server still starts, and every tool reports this
                // message (which names the file and says what to do), as for a missing profile.
                FailStartup(ex.ErrorCode, ex.Message);
                _initialized = true;
                return;
            }

            var profile = _sessionOptions.Profile is not null
                ? collection.GetByNameOrIndex(_sessionOptions.Profile)
                : collection.ActiveProfile;
            // The value may be a name or an index. When it is one profile's name and another's index, refuse as the CLI does.
            var named = _sessionOptions.Profile is { } selector ? collection.GetByName(selector) : null;
            if (profile is not null && named is not null && named.Index != profile.Index)
                FailStartup(ErrorCodes.Validation.InvalidArguments,
                    $"Profile '{_sessionOptions.Profile}' given with --profile is ambiguous: it is the index of one profile and the name of another. Restart this MCP server with an index in brackets: [{profile.Index}] or [{named.Index}] (the one with that name).");
            else if (profile is null && _sessionOptions.Profile is not null)
                FailStartup(ErrorCodes.Auth.ProfileNotFound,
                    $"Profile '{_sessionOptions.Profile}' given with --profile was not found at session startup. Run 'ppds auth list' to see profiles, then restart this MCP server with a listed name or index.");
            else if (profile is null)
                FailStartup(ErrorCodes.Auth.NoActiveProfile,
                    "No active profile configured at session startup. Run 'ppds auth create', then restart this MCP server.");
            else
            {
                _lockedProfile = CloneProfile(profile);
                var url = _sessionOptions.Environment is { } given ? EnvironmentAddress.Accept(given) : profile.Environment?.Url;
                if (_sessionOptions.Environment is null)
                    EnvironmentAddress.AnnounceSaved(profile.Environment, profile.DisplayIdentifier);
                _currentEnvironmentUrl = url is null ? null : EnvironmentConfirmationService.NormalizeUrl(url);
                _currentEnvironment = _currentEnvironmentUrl is null ? null :
                    profile.Environment is not null && EnvironmentConfirmationService.NormalizeUrl(profile.Environment.Url) == _currentEnvironmentUrl
                        ? CloneEnvironment(profile.Environment)
                        : new EnvironmentInfo { Url = _currentEnvironmentUrl, DisplayName = _currentEnvironmentUrl };
                if (_currentEnvironment is not null) _currentEnvironment.Url = _currentEnvironmentUrl!;
            }
            _initialized = true;
        }
        finally { _lockGate.Release(); }
    }

    // Logged once, at start-up: the person who set up the server sees it before any tool is called.
    private void FailStartup(string code, string message)
    {
        _startupError = (code, message);
        _loggerFactory.CreateLogger<McpToolContext>().LogError("{StartupError}", message);
    }

    private PpdsException NoProfile()
        => new(_startupError!.Value.Code, _startupError.Value.Message);

    private static AuthProfile CloneProfile(AuthProfile profile)
        => JsonSerializer.Deserialize<AuthProfile>(JsonSerializer.Serialize(profile))!;

    private static EnvironmentInfo? CloneEnvironment(EnvironmentInfo? environment)
        => environment is null ? null : JsonSerializer.Deserialize<EnvironmentInfo>(JsonSerializer.Serialize(environment))!;

    // Called only while holding the target gate: identity and current environment stay one snapshot.
    private AuthProfile CaptureProfile()
    {
        var profile = CloneProfile(_lockedProfile!);
        profile.Environment = CloneEnvironment(_currentEnvironment);
        return profile;
    }

    /// <summary>Changes only this session's future operations; captured operations keep their own target.</summary>
    public async Task SwitchEnvironmentAsync(EnvironmentInfo environment, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var target = EnvironmentConfirmationService.NormalizeUrl(environment.Url);
        await _lockGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lockedProfile is null) throw NoProfile();
            if (!string.Equals(target, _currentEnvironmentUrl, StringComparison.Ordinal))
                ValidateEnvironmentSwitch(target);
            _currentEnvironmentUrl = target;
            _currentEnvironment = CloneEnvironment(environment);
            _currentEnvironment!.Url = target;
        }
        finally { _lockGate.Release(); }
        // Calls already running keep the target they captured.
    }

    private async Task<(AuthProfile Profile, string Url)> CaptureTargetAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _lockGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lockedProfile is null) throw NoProfile();
            var url = _currentEnvironmentUrl ?? throw new PpdsException(ErrorCodes.Connection.EnvironmentNotFound,
                "No environment selected at session startup. Select an allowed environment with ppds_env_select, or restart this MCP server with --environment.");
            return (CaptureProfile(), url);
        }
        finally { _lockGate.Release(); }
    }

    // No tool writes. Should one ever call a shared service that does, that service refuses, because the target says
    // that the session is read-only.
    private EnvironmentConfirmationContext ReadOnlyTarget(AuthProfile profile, string environmentUrl)
        => EnvironmentConfirmationContext.FromProfile(profile, environmentUrl, _sessionId, isReadOnly: true);

    public void Dispose() => _lockGate.Dispose();

    /// <summary>
    /// Creates a service provider with full DI for the active profile.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A service provider configured for the active profile's environment.</returns>
    /// <exception cref="PpdsException">
    /// Thrown if no profile is active or no environment is selected.
    /// </exception>
    /// <remarks>
    /// Each call builds its own provider and connection pool. Dispose it after use.
    /// </remarks>
    public async Task<ServiceProvider> CreateServiceProviderAsync(CancellationToken cancellationToken = default)
    {
        var (profile, environmentUrl) = await CaptureTargetAsync(cancellationToken).ConfigureAwait(false);
        var environmentDisplayName = profile.Environment?.Url.TrimEnd('/') == environmentUrl
            ? profile.Environment.DisplayName : environmentUrl;

        if (ServiceProviderFactory is not null)
            return ServiceProviderFactory(
                new ResolvedConnectionInfo { Profile = profile, EnvironmentUrl = environmentUrl, EnvironmentDisplayName = environmentDisplayName },
                ReadOnlyTarget(profile, environmentUrl));

        var sources = new List<IConnectionSource>();

        try
        {
            var source = new ProfileConnectionSource(
                profile,
                environmentUrl,
                maxPoolSize: 52,
                deviceCodeCallback: null,
                environmentDisplayName: environmentDisplayName,
                credentialStore: _credentialStore);

            var adapter = new ProfileConnectionSourceAdapter(source);
            sources.Add(adapter);

            return CreateProviderFromSources(sources.ToArray(), _credentialStore, profile, environmentUrl, environmentDisplayName);
        }
        catch
        {
            foreach (var source in sources)
            {
                source.Dispose();
            }
            throw;
        }
    }

    /// <summary>
    /// Creates a service provider from connection sources.
    /// </summary>
    private ServiceProvider CreateProviderFromSources(
        IConnectionSource[] sources,
        ISecureCredentialStore credentialStore,
        AuthProfile profile,
        string environmentUrl,
        string? environmentDisplayName)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ResolvedConnectionInfo { Profile = profile, EnvironmentUrl = environmentUrl,
            EnvironmentDisplayName = environmentDisplayName });
        services.AddSingleton<IEnvironmentConfirmationContext>(ReadOnlyTarget(profile, environmentUrl));

        // Configure minimal logging.
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Warning);
            builder.AddProvider(new LoggerFactoryProvider(_loggerFactory));
        });

        // Register credential store FIRST (DI owns lifecycle, not this child provider).
        // AddCliApplicationServices → AddAuthServices uses TryAddSingleton, so this
        // per-tool-context instance wins over the default NativeCredentialStore.
        services.AddSingleton<ISecureCredentialStore>(credentialStore);

        var dataverseOptions = new DataverseOptions();
        services.AddSingleton<IOptions<DataverseOptions>>(new OptionsWrapper<DataverseOptions>(dataverseOptions));

        var poolOptions = new ConnectionPoolOptions
        {
            Enabled = true,
            DisableAffinityCookie = true
        };

        // Register shared services (IThrottleTracker, IBulkOperationExecutor, IMetadataQueryService, etc.).
        services.RegisterDataverseServices();

        // Register CLI application services — the 12 domain services (IPluginTraceService,
        // ISolutionService, IWebResourceService, …) relocated out of PPDS.Dataverse now live
        // here, plus IShakedownGuard. MCP tools resolve these from this child provider, so
        // they must be registered here too (not only in PPDS.Mcp.Program.cs).
        services.AddCliApplicationServices();
        services.AddMcpSafetyPolicies();

        // Connection pool with factory delegate.
        services.AddSingleton<IDataverseConnectionPool>(sp => PoolFactory?.Invoke(sources)
            ?? new DataverseConnectionPool(
                sources,
                sp.GetRequiredService<IThrottleTracker>(),
                poolOptions,
                sp.GetRequiredService<ILogger<DataverseConnectionPool>>()));

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Simple logger provider that wraps an existing ILoggerFactory.
    /// </summary>
    private sealed class LoggerFactoryProvider : ILoggerProvider
    {
        private readonly ILoggerFactory _factory;

        public LoggerFactoryProvider(ILoggerFactory factory)
        {
            _factory = factory;
        }

        public ILogger CreateLogger(string categoryName) => _factory.CreateLogger(categoryName);

        public void Dispose()
        {
            // Don't dispose the factory - it's owned externally.
        }
    }
}
