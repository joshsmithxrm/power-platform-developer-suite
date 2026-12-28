using Microsoft.Extensions.Logging;
using PPDS.Auth;
using PPDS.Auth.Credentials;
using PPDS.Auth.Discovery;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Dataverse.Security;

namespace PPDS.Mcp.Infrastructure;

public sealed partial class McpToolContext
{
    // Offline regression seams. Production uses the real providers only after policy checks.
    internal Func<AuthProfile, string, CancellationToken, Task<EnvironmentResolutionResult>>? DirectEnvironmentResolver { get; init; }
    internal Func<AuthProfile, CancellationToken, Task<IReadOnlyList<DiscoveredEnvironment>>>? EnvironmentDiscovery { get; init; }

    internal async Task<EnvironmentResolutionResult> ResolveEnvironmentSelectionAsync(
        string identifier, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var profile = await GetActiveProfileAsync(cancellationToken).ConfigureAwait(false);
        identifier = identifier.Trim();

        // URL-shaped input never reaches a generic resolver until policy permits its exact URL.
        // Names use discovery below, so no future direct-resolution heuristic can bypass this check.
        var absolute = Uri.TryCreate(identifier, UriKind.Absolute, out _);
        var dataverseHost = identifier.Contains(".crm", StringComparison.OrdinalIgnoreCase)
            && identifier.Contains(".dynamics.com", StringComparison.OrdinalIgnoreCase);
        if (absolute || identifier.Contains("://", StringComparison.Ordinal)
            || identifier.StartsWith("//", StringComparison.Ordinal) || dataverseHost)
        {
            var candidate = !absolute && dataverseHost && !identifier.Contains("://", StringComparison.Ordinal)
                ? "https://" + identifier : identifier;
            var target = EnvironmentConfirmationService.NormalizeUrl(candidate);
            ValidateSelectionTarget(profile, target);
            cancellationToken.ThrowIfCancellationRequested();
            if (DirectEnvironmentResolver is not null)
                return await DirectEnvironmentResolver(profile, target, cancellationToken).ConfigureAwait(false);

            using var resolver = new EnvironmentResolutionService(profile, credentialStore: _credentialStore);
            return await resolver.ResolveAsync(target, cancellationToken).ConfigureAwait(false);
        }

        var global = GlobalDiscoveryService.SupportsGlobalDiscovery(profile.AuthMethod);
        if (!global && !BapEnvironmentService.SupportsAuthMethod(profile.AuthMethod))
            throw new PpdsException(ErrorCodes.Operation.NotSupported,
                $"This session's profile signs in with {profile.AuthMethod}, which cannot look up environments by name. {DescribeAllowedEnvironments()}");

        IReadOnlyList<DiscoveredEnvironment> environments;
        if (EnvironmentDiscovery is not null)
            environments = await EnvironmentDiscovery(profile, cancellationToken).ConfigureAwait(false);
        else if (global)
        {
            using var discovery = GlobalDiscoveryService.FromProfile(profile);
            environments = await discovery.DiscoverEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            try
            {
                using var discovery = await BapEnvironmentService.FromProfileAsync(
                    profile, _credentialStore, cancellationToken).ConfigureAwait(false);
                environments = await discovery.DiscoverEnvironmentsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (AuthenticationException ex) when (ex.ErrorCode?.StartsWith("Auth.BapApi", StringComparison.Ordinal) == true)
            {
                throw LookupFailed(ex);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Exact matches only (#1834): part of a name or URL selects nothing, and a name that more than one
        // environment carries is refused, both before the allowlist check and before anything is sent.
        DiscoveredEnvironment? resolved;
        try
        {
            resolved = EnvironmentResolver.Resolve(environments, identifier);
        }
        catch (AmbiguousMatchException ex)
        {
            return EnvironmentResolutionResult.Failed(ex.Message, AuthErrorCodes.EnvironmentAmbiguous);
        }

        if (resolved is null)
            return EnvironmentResolutionResult.Failed(
                EnvironmentResolver.DescribeNoMatch(environments, identifier) + (global ? "\nUse ppds_env_list to see all environments." : ""),
                AuthErrorCodes.EnvironmentNotFound);
        var resolvedUrl = EnvironmentConfirmationService.NormalizeUrl(resolved.ApiUrl);
        ValidateSelectionTarget(profile, resolvedUrl);
        return EnvironmentResolutionResult.Succeeded(new EnvironmentInfo
        {
            Url = resolvedUrl,
            DisplayName = resolved.FriendlyName,
            UniqueName = resolved.UniqueName,
            OrganizationId = resolved.Id != Guid.Empty ? resolved.Id.ToString() : null,
            EnvironmentId = resolved.EnvironmentId,
            Type = resolved.EnvironmentType,
            Region = resolved.Region
        }, global ? ResolutionMethod.GlobalDiscovery : ResolutionMethod.BapDiscovery);
    }

    /// <summary>
    /// What ppds_env_select answers when no environment was selected. A refused sign-in keeps its own code and message,
    /// which say how to sign in (as <see cref="ExceptionMapper.FindSignInRefusal"/> does for exceptions).
    /// </summary>
    internal PpdsException SelectionFailed(string environment, EnvironmentResolutionResult result)
    {
        var code = result.ErrorCode switch
        {
            // The code the daemon uses for it (#1719).
            AuthErrorCodes.EnvironmentNotFound => ErrorCodes.Connection.EnvironmentNotFound,
            AuthErrorCodes.EnvironmentAmbiguous => ErrorCodes.Connection.AmbiguousEnvironment,
            ErrorCodes.Auth.InteractiveSignInBlocked or ErrorCodes.Auth.TokenCacheUnavailable or ErrorCodes.Auth.WrongAccount
                or ErrorCodes.Auth.SignInTimedOut or ErrorCodes.Operation.Cancelled => result.ErrorCode,
            _ => null
        };
        if (code is not null)
            return new PpdsException(code, result.ErrorMessage!);

        // The address that was tried, not the one that was given.
        environment = EnvironmentAddress.Secure(environment);
        // PPDS's own text, which says what to install (#2547).
        if (result.Cause is { } cause && ExceptionMapper.FindMissingKeyringLibrary(cause) is { } missing)
            return new PpdsException(ErrorCodes.Connection.Failed,
                $"Could not connect to '{environment}', so the environment was not changed. {missing.Message}", cause);

        // The message can carry the server's own text, which stays out of the answer.
        LogReason($"Could not connect to '{environment}'", result.ErrorMessage);
        return new PpdsException(ErrorCodes.Connection.Failed,
            $"Could not connect to '{environment}' with this session's profile, so the environment was not changed. " +
            "Check the URL, and that the profile's user or application has access to that environment. The server's log has the reason.");
    }

    // For the person who set up the server: the answer to the client leaves the reason out.
    private void LogReason(string what, string? reason)
        => _loggerFactory.CreateLogger<McpToolContext>().LogWarning("{What}: {Reason}", what, ConnectionStringRedactor.RedactExceptionMessage(reason));

    /// <summary>
    /// The Power Platform API did not list the environments, so a name cannot be looked up. A URL needs no list.
    /// </summary>
    internal PpdsException LookupFailed(AuthenticationException ex)
    {
        // The other failures can carry the server's own text, which stays out of the answer.
        var reason = ex.ErrorCode switch
        {
            AuthErrorCodes.BapApiForbidden => "its application is not registered as a Power Platform management application",
            AuthErrorCodes.BapApiUnauthorized => "the Power Platform API did not accept its sign-in",
            AuthErrorCodes.BapApiTimeout => "the Power Platform API did not answer in time",
            _ => "the list of environments could not be read"
        };
        LogReason("Could not look up environments by name", ex.Message);
        return new PpdsException(ErrorCodes.Connection.DiscoveryFailed,
            $"This session's profile cannot look up environments by name: {reason}. The server's log has more. {DescribeAllowedEnvironments()}", ex);
    }

    private void ValidateSelectionTarget(AuthProfile profile, string target)
    {
        if (profile.Environment is null
            || !string.Equals(EnvironmentConfirmationService.NormalizeUrl(profile.Environment.Url), target, StringComparison.Ordinal))
            ValidateEnvironmentSwitch(target);
    }
}
