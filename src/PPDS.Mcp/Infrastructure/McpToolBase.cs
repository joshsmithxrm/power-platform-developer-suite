using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// Base class for all MCP tools. Gates service provider access behind parameter validation,
/// making it impossible to reach Dataverse without validating required parameters first.
/// </summary>
public abstract class McpToolBase
{
    /// <summary>
    /// The shared MCP tool context providing access to profiles, pools, and services.
    /// </summary>
    protected McpToolContext Context { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="McpToolBase"/> class.
    /// </summary>
    /// <param name="context">The MCP tool context.</param>
    protected McpToolBase(McpToolContext context)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Validates required parameters, then creates a service provider for the active profile.
    /// This is the only way for tools to obtain a service provider, ensuring parameter
    /// validation always happens before the expensive profile/connection setup.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="requiredParams">
    /// Name-value pairs for required parameters. Null values throw <see cref="ArgumentNullException"/>,
    /// empty/whitespace strings throw <see cref="ArgumentException"/>.
    /// </param>
    /// <returns>A service provider configured for the active profile's environment.</returns>
    protected async Task<ServiceProvider> CreateScopeAsync(
        CancellationToken cancellationToken,
        params (string name, object? value)[] requiredParams)
    {
        foreach (var (name, value) in requiredParams)
        {
            ArgumentNullException.ThrowIfNull(value, name);

            if (value is string s && string.IsNullOrWhiteSpace(s))
                throw new ArgumentException($"'{name}' cannot be empty.", name);
        }

        return await Context.CreateServiceProviderAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The refusal a tool throws when this session is read-only (started without <c>--allow-writes</c>, #1786): a
    /// <see cref="PpdsException"/> with <see cref="EnvironmentConfirmationErrorCodes.ReadOnly"/>, the code the shared
    /// confirmation service uses, so every write tool reports the refusal the same way (#1719).
    /// <see cref="McpToolErrorHelper"/> adds the sentence naming <c>--allow-writes</c>.
    /// </summary>
    /// <param name="message">What was refused, ending with the statement that the session is read-only.</param>
    /// <returns>The exception to throw.</returns>
    protected static PpdsException ReadOnlyRefusal(string message)
        => new(EnvironmentConfirmationErrorCodes.ReadOnly, message);

    /// <summary>
    /// The description of the <c>confirmEnvironment</c> parameter every writing tool takes (#1720).
    /// </summary>
    public const string ConfirmEnvironmentDescription =
        "URL of the environment this session writes to, as ppds_auth_who reports it. Required for the first write " +
        "in this session to an environment whose protection is not Development (type Production, an explicit Production " +
        "or Test protection setting, or no saved type); a URL that does not match the session's environment is refused. " +
        "A dryRun=true preview needs none and checks none.";

    /// <summary>
    /// Asks the shared environment confirmation service, the one the form tools use, whether this write may go to the
    /// call's target (#1720). It compares <paramref name="confirmEnvironment"/>, normalised, with the environment URL the
    /// scope was created for, and reads the target's protection from the local environment configuration; it sends
    /// nothing to Dataverse. Call it after <see cref="CreateScopeAsync"/> and before resolving the service that writes,
    /// so a refusal comes before any connection is opened. A refusal is a <see cref="PpdsException"/> with
    /// <see cref="EnvironmentConfirmationErrorCodes.Required"/>, <see cref="EnvironmentConfirmationErrorCodes.TargetMismatch"/>
    /// or <see cref="EnvironmentConfirmationErrorCodes.InvalidUrl"/>.
    /// </summary>
    /// <param name="scope">The service provider from <see cref="CreateScopeAsync"/>.</param>
    /// <param name="operation">The operation named in a refusal, normally the tool name.</param>
    /// <param name="confirmEnvironment">The tool's <c>confirmEnvironment</c> argument, or null when it was not given.</param>
    /// <param name="dryRun">True for a write-free preview, which needs no acknowledgement (as for the form tools).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    protected static Task ConfirmEnvironmentAsync(
        IServiceProvider scope,
        string operation,
        string? confirmEnvironment,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (dryRun)
            return Task.CompletedTask;

        return scope.GetRequiredService<IEnvironmentConfirmationService>()
            .EnsureConfirmedAsync(operation, confirmEnvironment, cancellationToken);
    }
}
