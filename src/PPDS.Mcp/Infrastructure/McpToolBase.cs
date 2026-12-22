using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;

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
}
