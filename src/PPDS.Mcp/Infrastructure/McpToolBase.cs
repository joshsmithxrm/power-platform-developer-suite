using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;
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
    /// Reads an argument that must be a record id, by the rule of the command line (<see cref="RecordIdText"/>, #1949):
    /// .NET's own GUID parser reads some damaged ids as the id of another record.
    /// </summary>
    /// <param name="value">The argument, exactly as given.</param>
    /// <param name="parameter">Its name.</param>
    /// <exception cref="PpdsValidationException">The value is not exactly a record id.</exception>
    protected static Guid ReadRecordId(string? value, string parameter)
        => RecordIdText.TryParse(value, out var id)
            ? id
            : throw InvalidRecordId(parameter, $"'{parameter}' is not a record id: {RecordIdText.Rule}.");

    /// <summary>
    /// For an argument that takes a record id or a name: refuses text that resembles an id without being exactly one,
    /// instead of looking it up as a name.
    /// </summary>
    /// <param name="value">The argument, exactly as given.</param>
    /// <param name="parameter">Its name.</param>
    /// <exception cref="PpdsValidationException">The value is a damaged record id.</exception>
    protected static void RefuseDamagedRecordId(string? value, string parameter)
    {
        if (RecordIdText.IsDamagedId(value))
            throw InvalidRecordId(parameter, $"'{parameter}' resembles a record id but is not exactly one: {RecordIdText.Rule}.");
    }

    private static PpdsValidationException InvalidRecordId(string parameter, string message)
        => new(parameter, message) { Context = new Dictionary<string, object> { ["field"] = parameter } };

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
    /// The description of the <c>confirmEnvironment</c> parameter of the tools that delete, or write many records or
    /// components in one call, which need it on every call to a protected environment (#1720, maintainer decision D6).
    /// </summary>
    public const string ConfirmEnvironmentEveryCallDescription =
        "URL of the environment this session writes to, as ppds_auth_who reports it. Required on every call of this tool " +
        "to an environment whose protection is not Development (type Production, an explicit Production or Test protection " +
        "setting, or no saved type): this tool deletes, or writes many records or components in one call, so an earlier " +
        "acknowledgement in this session does not cover it. A URL that does not match the session's environment is refused.";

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

    /// <summary>
    /// The check for a tool that deletes, or writes many records or components in one call (#1720, maintainer decision
    /// D6): as <see cref="ConfirmEnvironmentAsync"/>, and in addition, on a target whose protection is not Development,
    /// <paramref name="confirmEnvironment"/> must be given on this call; an acknowledgement given earlier in the session
    /// by any tool does not cover it. A missing value is refused with
    /// <see cref="EnvironmentConfirmationErrorCodes.Required"/> before the service that writes is resolved.
    /// </summary>
    /// <param name="scope">The service provider from <see cref="CreateScopeAsync"/>.</param>
    /// <param name="operation">The operation named in a refusal, normally the tool name.</param>
    /// <param name="confirmEnvironment">The tool's <c>confirmEnvironment</c> argument, or null when it was not given.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    protected static async Task ConfirmEnvironmentEveryCallAsync(
        IServiceProvider scope,
        string operation,
        string? confirmEnvironment,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var confirmation = scope.GetRequiredService<IEnvironmentConfirmationService>();
        // Read-only, unresolved target, mismatched or invalid URL, unreadable policy, and a first unconfirmed write.
        await confirmation.EnsureConfirmedAsync(operation, confirmEnvironment, cancellationToken).ConfigureAwait(false);
        if (confirmEnvironment is not null)
            return;

        // Passed without a value: the target is Development, or an earlier call in this session acknowledged it.
        // The second is not enough for this tool.
        var target = EnvironmentConfirmationService.NormalizeUrl(confirmation.Context.EnvironmentUrl);
        EnvironmentConfig? config;
        try
        {
            config = await scope.GetRequiredService<IEnvironmentConfigService>()
                .GetConfigAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(EnvironmentConfirmationErrorCodes.PolicyUnavailable,
                $"Could not resolve write protection for '{target}'. No write was performed.", ex);
        }

        var type = config?.Type ?? EnvironmentType.Unknown;
        var protection = WriteProtectionResolver.Resolve(type, config?.Protection);
        if (protection is not ProtectionLevel.Development)
            throw new PpdsException(EnvironmentConfirmationErrorCodes.Required,
                $"Confirm '{operation}' against '{target}' (type: {type}, protection: {protection}) with confirmEnvironment " +
                "on this call: it deletes, or writes many records or components at once, so an earlier acknowledgement in " +
                "this session does not cover it. No write was performed.");
    }
}
