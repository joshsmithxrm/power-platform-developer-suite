using PPDS.Auth.Profiles;
using PPDS.Auth;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Services.Environment;

/// <summary>Session-owned acknowledgements. Never persisted to the profile store.</summary>
public sealed class EnvironmentAcknowledgementStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _acknowledgements = new(StringComparer.Ordinal);

    internal bool Check(string key, string policy, bool acknowledge)
    {
        lock (_gate)
        {
            if (acknowledge)
            {
                _acknowledgements[key] = policy;
                return true;
            }

            if (_acknowledgements.TryGetValue(key, out var priorPolicy) && priorPolicy == policy)
                return true;

            _acknowledgements.Remove(key);
            return false;
        }
    }
}

/// <summary>Enforces the effective write protection for a captured operation target.</summary>
public sealed class EnvironmentConfirmationService : IEnvironmentConfirmationService
{
    private readonly IShakedownGuard _shakedown;
    private readonly IEnvironmentConfigService _configuration;
    private readonly EnvironmentAcknowledgementStore _acknowledgements;
    private readonly IEnvironmentTypeReader? _typeReader;

    // One command or request checks several times. The daemon keeps its services as long as the editor is open, so an
    // answer, also a failed one, must not count for longer.
    private static readonly TimeSpan ReportedTypeLifetime = TimeSpan.FromMinutes(1);
    private sealed record Reported(ReportedEnvironment? Environment, long At);
    private volatile Reported? _reported;

    public IEnvironmentConfirmationContext Context { get; }

    public EnvironmentConfirmationService(
        IShakedownGuard shakedown,
        IEnvironmentConfirmationContext context,
        IEnvironmentConfigService configuration,
        EnvironmentAcknowledgementStore acknowledgements,
        IEnvironmentTypeReader? typeReader = null)
    {
        _typeReader = typeReader;
        _shakedown = shakedown ?? throw new ArgumentNullException(nameof(shakedown));
        Context = context ?? throw new ArgumentNullException(nameof(context));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _acknowledgements = acknowledgements ?? throw new ArgumentNullException(nameof(acknowledgements));
    }

    public async Task EnsureConfirmedAsync(
        string operation,
        string? confirmedEnvironment = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Every caller is about to write, so a shakedown refuses here even when the environment is confirmed.
        _shakedown.EnsureCanMutate(operation);
        if (Context.IsReadOnly)
            throw new PpdsException(EnvironmentConfirmationErrorCodes.ReadOnly,
                $"'{operation}' is disabled because this session is read-only.");

        if (string.IsNullOrWhiteSpace(Context.SessionId) ||
            string.IsNullOrWhiteSpace(Context.ProfileIdentity) ||
            string.IsNullOrWhiteSpace(Context.EnvironmentUrl))
            throw new PpdsException(EnvironmentConfirmationErrorCodes.Unresolved,
                "A resolved session, authenticated identity, and environment are required before writing.");

        var target = NormalizeUrl(Context.EnvironmentUrl);
        var supplied = confirmedEnvironment is not null;
        var confirmedTarget = !supplied ? null : NormalizeOrganizationUrl(confirmedEnvironment!)
            ?? throw new PpdsException(EnvironmentConfirmationErrorCodes.InvalidUrl,
                "The environment to confirm (--confirm-env or confirmEnvironment) must be its full URL, starting with https:// " +
                "and without credentials, query or fragment. No write was performed.");
        if (supplied && !string.Equals(target, confirmedTarget, StringComparison.Ordinal))
            throw new PpdsException(EnvironmentConfirmationErrorCodes.TargetMismatch,
                $"The acknowledgement does not match the resolved target '{target}'. No write was performed.");

        // A confirmed environment is not asked for its type: the answer would change nothing.
        var config = await ReadConfigAsync(target, cancellationToken).ConfigureAwait(false);
        var policy = $"{config?.Type}|{config?.Protection}";
        var key = $"{Context.SessionId}\n{Context.ProfileIdentity}\n{target}";
        if (_acknowledgements.Check(key, policy, supplied))
            return;

        var state = await ResolveProtectionAsync(target, config, cancellationToken).ConfigureAwait(false);
        if (state.NeedsConfirmation)
            throw new PpdsException(EnvironmentConfirmationErrorCodes.Required,
                $"Confirm '{operation}' against '{target}' {state.Describe()} " +
                $"with --confirm-env {target} or confirmEnvironment before writing.{state.Note}");
    }

    /// <inheritdoc />
    public async Task<EnvironmentWriteProtection> GetProtectionAsync(CancellationToken cancellationToken = default)
    {
        var target = NormalizeUrl(Context.EnvironmentUrl);
        var config = await ReadConfigAsync(target, cancellationToken).ConfigureAwait(false);
        return await ResolveProtectionAsync(target, config, cancellationToken).ConfigureAwait(false);
    }

    private Task<EnvironmentConfig?> ReadConfigAsync(string target, CancellationToken cancellationToken)
        => ReadConfigAsync(target, () => _configuration.GetConfigAsync(target, cancellationToken));

    private static async Task<EnvironmentConfig?> ReadConfigAsync(string target, Func<Task<EnvironmentConfig?>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (EnvironmentConfigFileException ex)
        {
            // Carries the file, entry and field, so the user knows what to correct (#1829).
            throw new PpdsException(EnvironmentConfirmationErrorCodes.PolicyUnavailable,
                $"Could not resolve write protection for '{target}'. No write was performed. {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw new PpdsException(EnvironmentConfirmationErrorCodes.PolicyUnavailable,
                $"Could not resolve write protection for '{target}'. No write was performed.", ex);
        }
    }

    private async Task<EnvironmentWriteProtection> ResolveProtectionAsync(
        string target, EnvironmentConfig? config, CancellationToken cancellationToken)
    {
        var note = "";
        ReportedEnvironment? reported = null;
        var asks = _typeReader is not null && !WriteProtectionResolver.HasSavedChoice(config);
        if (asks)
        {
            reported = await ReadReportedAsync(target, cancellationToken).ConfigureAwait(false);
            // The user may have saved the type under another address of the same environment. It wins there too.
            if (reported is not null && await ReadConfigAsync(target, () => _configuration.FindSavedChoiceAsync(
                    [target, .. reported.Addresses], cancellationToken)).ConfigureAwait(false) is { } other)
            {
                (config, reported, asks) = (other, null, false);
                note = $" This is saved for {other.Url}, another address of the same environment.";
            }
        }

        var reportedType = EnvironmentConfigService.ParseDiscoveryType(reported?.Type);
        return new EnvironmentWriteProtection(target, config?.Type ?? reportedType,
            WriteProtectionResolver.ResolveForConfirmation(config, reportedType),
            WriteProtectionResolver.ExplainMissingType(config, asks, reported?.Type) + note, reported?.Type,
            IsTypeSaved: config?.Type is not null);
    }

    private async Task<ReportedEnvironment?> ReadReportedAsync(string target, CancellationToken cancellationToken)
    {
        if (_reported is { } known && System.Environment.TickCount64 - known.At < ReportedTypeLifetime.TotalMilliseconds)
            return known.Environment;
        ReportedEnvironment? environment;
        try
        {
            environment = await _typeReader!.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DataverseConnectionException ex) when (ExceptionMapper.Map(ex).Code == ErrorCodes.Connection.Failed)
        {
            // Asking to confirm the address would lead nowhere: it may be the address that is wrong (#2551).
            throw new PpdsException(ErrorCodes.Connection.Failed,
                $"Could not connect to '{target}'. Check the address and that the profile can sign in there.", ex);
        }

        _reported = new Reported(environment, System.Environment.TickCount64);
        return environment;
    }

    /// <summary>
    /// Canonicalizes only harmless URL variations, without fuzzy environment matching. An http address is the same
    /// environment as its https address, which is the one PPDS connects to (<see cref="EnvironmentAddress"/>).
    /// </summary>
    public static string NormalizeUrl(string value)
        => NormalizeOrganizationUrl(value) ?? throw new PpdsException(EnvironmentConfirmationErrorCodes.InvalidUrl,
            "Environment acknowledgement must be an absolute organization URL without credentials, query, or fragment.");

    internal static string NormalizeConnectionUrl(string value)
        => NormalizeOrganizationUrl(value) ?? throw new PpdsException(EnvironmentConfirmationErrorCodes.InvalidUrl,
            "Connection URL must be an absolute organization URL without credentials, query, or fragment.");

    internal static string? NormalizeOrganizationUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(EnvironmentAddress.Secure(value), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            return null;

        return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped).ToLowerInvariant()
            + uri.AbsolutePath.TrimEnd('/');
    }
}

/// <summary>Compatibility for directly constructed read services; missing context fails closed on writes.</summary>
internal sealed class MissingEnvironmentConfirmationService : IEnvironmentConfirmationService
{
    public static readonly MissingEnvironmentConfirmationService Instance = new();
    public IEnvironmentConfirmationContext Context { get; } = new EnvironmentConfirmationContext("", "", "");
    public Task EnsureConfirmedAsync(string operation, string? confirmedEnvironment = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw Unresolved();
    }

    public Task<EnvironmentWriteProtection> GetProtectionAsync(CancellationToken cancellationToken = default)
        => throw Unresolved();

    private static PpdsException Unresolved() => new(EnvironmentConfirmationErrorCodes.Unresolved,
        "A resolved environment confirmation context is required before writing.");
}

