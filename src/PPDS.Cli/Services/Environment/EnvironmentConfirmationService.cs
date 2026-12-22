using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;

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

    public IEnvironmentConfirmationContext Context { get; }

    public EnvironmentConfirmationService(
        IShakedownGuard shakedown,
        IEnvironmentConfirmationContext context,
        IEnvironmentConfigService configuration,
        EnvironmentAcknowledgementStore acknowledgements)
    {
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

        var state = await ReadProtectionAsync(target, cancellationToken).ConfigureAwait(false);
        var policy = $"{state.Type}|{state.Protection}";
        var key = $"{Context.SessionId}\n{Context.ProfileIdentity}\n{target}";
        var acknowledged = _acknowledgements.Check(key, policy, supplied);
        if (state.NeedsConfirmation && !acknowledged)
            throw new PpdsException(EnvironmentConfirmationErrorCodes.Required,
                $"Confirm '{operation}' against '{target}' {state.Describe()} " +
                $"with --confirm-env {target} or confirmEnvironment before writing.{state.MissingTypeNote}");
    }

    /// <inheritdoc />
    public Task<EnvironmentWriteProtection> GetProtectionAsync(CancellationToken cancellationToken = default)
        => ReadProtectionAsync(NormalizeUrl(Context.EnvironmentUrl), cancellationToken);

    private async Task<EnvironmentWriteProtection> ReadProtectionAsync(string target, CancellationToken cancellationToken)
    {
        EnvironmentConfig? config;
        try
        {
            config = await _configuration.GetConfigAsync(target, cancellationToken).ConfigureAwait(false);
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

        var type = config?.Type ?? EnvironmentType.Unknown;
        return new EnvironmentWriteProtection(target, type, WriteProtectionResolver.Resolve(type, config?.Protection),
            WriteProtectionResolver.ExplainMissingType(config));
    }

    /// <summary>Canonicalizes only harmless URL variations, without fuzzy environment matching.</summary>
    public static string NormalizeUrl(string value)
        => NormalizeOrganizationUrl(value) ?? throw new PpdsException(EnvironmentConfirmationErrorCodes.InvalidUrl,
            "Environment acknowledgement must be an absolute organization URL without credentials, query, or fragment.");

    internal static string NormalizeConnectionUrl(string value)
        => NormalizeOrganizationUrl(value) ?? throw new PpdsException(EnvironmentConfirmationErrorCodes.InvalidUrl,
            "Connection URL must be an absolute organization URL without credentials, query, or fragment.");

    internal static string? NormalizeOrganizationUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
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

