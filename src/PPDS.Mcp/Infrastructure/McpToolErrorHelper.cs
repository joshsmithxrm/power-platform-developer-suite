using System.ServiceModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using ModelContextProtocol;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Security;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// Helper for converting PPDS exceptions into structured MCP error content.
/// </summary>
/// <remarks>
/// The ModelContextProtocol SDK (v0.2.0-preview.3) catches tool exceptions and returns:
/// - For <see cref="McpException"/>: uses <c>ex.Message</c> verbatim in the error content.
/// - For other exceptions: returns a generic "An error occurred invoking 'tool'." message.
///
/// By throwing <see cref="McpException"/> with a JSON-encoded structured payload as the message,
/// we surface <see cref="PpdsException.ErrorCode"/>, <see cref="PpdsException.UserMessage"/>,
/// and <see cref="PpdsException.Context"/> to MCP clients so they can distinguish failure modes
/// programmatically. Shakedown finding H7 (2026-04-20).
/// </remarks>
public static class McpToolErrorHelper
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Throws an <see cref="McpException"/> carrying structured PPDS error information.
    /// The message is a JSON object containing <c>errorCode</c>, <c>userMessage</c>, and
    /// optional <c>context</c> so MCP clients can parse structured error details.
    /// </summary>
    /// <param name="ex">The originating <see cref="PpdsException"/>.</param>
    /// <exception cref="McpException">Always thrown.</exception>
    public static void ThrowStructuredError(PpdsException ex)
        => throw new McpException(StructuredError(ex), McpErrorCode.InternalError);

    /// <summary>The JSON text that <see cref="ThrowStructuredError(PpdsException)"/> sends for <paramref name="ex"/>.</summary>
    /// <param name="ex">The originating <see cref="PpdsException"/>.</param>
    internal static string StructuredError(PpdsException ex)
    {
        var payload = new StructuredErrorPayload
        {
            ErrorCode = ex.ErrorCode,
            UserMessage = WithAllowWritesHint(ex.ErrorCode, ex.UserMessage),
            Context = ex.Context?.ToDictionary(k => k.Key, v => v.Value?.ToString())
        };

        return JsonSerializer.Serialize(payload, SerializerOptions);
    }

    /// <summary>
    /// Throws an <see cref="McpException"/> carrying a generic error description for
    /// non-PPDS exceptions. Avoids leaking internal exception messages to MCP clients.
    /// A <see cref="MetadataValidationException"/> from the shared metadata authoring service
    /// is reported with its own error code, message and field instead (see
    /// <see cref="ThrowMetadataValidationError"/>).
    /// </summary>
    /// <param name="ex">The originating exception.</param>
    /// <exception cref="McpException">Always thrown.</exception>
    public static void ThrowStructuredError(Exception ex)
    {
        if (ex is MetadataValidationException validation)
            ThrowMetadataValidationError(validation);

        ThrowIfSignInIsNeeded(ex);

        // The environments file holds a value PPDS cannot read: the message names the file, entry and field (#1829).
        if (ex is PPDS.Auth.Profiles.EnvironmentConfigFileException file)
        {
            var filePayload = new StructuredErrorPayload { ErrorCode = file.ErrorCode, UserMessage = file.Message };
            throw new McpException(JsonSerializer.Serialize(filePayload, SerializerOptions), McpErrorCode.InternalError);
        }

        // The profile store refused (the profiles file cannot be read, #2001, or another process changed the profile,
        // #1828): the message names the file and says what to do. Today no tool reads profiles after start-up.
        if (ex is PPDS.Auth.Profiles.ProfileStoreException profiles)
        {
            var profilesPayload = new StructuredErrorPayload { ErrorCode = profiles.ErrorCode, UserMessage = profiles.Message };
            throw new McpException(JsonSerializer.Serialize(profilesPayload, SerializerOptions), McpErrorCode.InternalError);
        }

        var payload = new StructuredErrorPayload
        {
            ErrorCode = ErrorCodes.Operation.Internal,
            UserMessage = "An internal error occurred. See server logs for details."
        };

        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        throw new McpException(json, McpErrorCode.InternalError);
    }

    /// <summary>
    /// For a tool that only reads: says why Dataverse refused the read, so an agent can correct its request or choose
    /// another way (#2357). <see cref="DataverseRefusal"/> words the reason, as for the
    /// daemon. A <see cref="PpdsException"/> keeps its code and message, and
    /// the reason follows. Every other failure is reported as <see cref="ThrowStructuredError(Exception)"/> does.
    /// </summary>
    /// <param name="ex">The originating exception.</param>
    /// <param name="table">The table the caller named, for a tool that reads one table.</param>
    /// <exception cref="McpException">Always thrown.</exception>
    public static void ThrowReadError(Exception ex, string? table = null)
    {
        ThrowIfSignInIsNeeded(ex);

        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is not FaultException<OrganizationServiceFault> fault)
                continue;

            if (ex is PpdsException ppds)
                ThrowStructuredError(new PpdsException(ppds.ErrorCode, DataverseRefusal.Message(ppds), ex) { Context = ppds.Context });

            // Dataverse's error code does not tell a missing table from any other missing record, such as the user.
            if (table is not null && Regex.IsMatch(fault.Message, $@"\bentity with (a )?name (= )?'?{Regex.Escape(table)}\b", RegexOptions.IgnoreCase))
            {
                ThrowStructuredError(new PpdsException(ErrorCodes.Operation.NotFound,
                    $"Table '{table}' does not exist in this environment. Give its logical name, such as 'account'; " +
                    "ppds_metadata_entities lists them.", ex));
            }

            ThrowStructuredError(new PpdsException(ErrorCodes.Query.ExecutionFailed, DataverseRefusal.Reason(fault), ex));
        }

        if (ex is PpdsException own)
            ThrowStructuredError(own);
        ThrowStructuredError(ex);
    }

    /// <summary>
    /// The saved sign-in is missing or cannot be read, and no window may open: PPDS's own message says how to sign in.
    /// </summary>
    private static void ThrowIfSignInIsNeeded(Exception ex)
    {
        var error = ExceptionMapper.Map(ex);
        if (error.Code is ErrorCodes.Auth.InteractiveSignInBlocked or ErrorCodes.Auth.TokenCacheUnavailable)
            ThrowStructuredError(new PpdsException(error.Code, error.Message, ex));
    }

    /// <summary>
    /// On the MCP host <c>Environment.ReadOnly</c> means only that this session was not started with
    /// <c>--allow-writes</c>, whether a tool refused or the shared confirmation service did. Every such refusal names
    /// that option, so a client or agent learns how writes are allowed (#1786).
    /// </summary>
    private static string WithAllowWritesHint(string errorCode, string message)
        => errorCode == PPDS.Cli.Services.Environment.EnvironmentConfirmationErrorCodes.ReadOnly
            && !message.Contains("--allow-writes", StringComparison.Ordinal)
                ? $"{message} {McpSessionOptions.AllowWritesHint}"
                : message;

    /// <summary>
    /// Mirrors the CLI, which reports a metadata validation failure as its error code and message. The message is
    /// service-owned text built from caller-supplied identifiers; the inner exception (for example a Dataverse
    /// fault) is never read, so server diagnostic text stays withheld. The failing request field, when known, is
    /// added as <c>context.field</c>.
    /// </summary>
    private static void ThrowMetadataValidationError(MetadataValidationException ex)
    {
        var payload = new StructuredErrorPayload
        {
            ErrorCode = ex.ErrorCode,
            UserMessage = ex.Message,
            Context = ex.Field is null ? null : new Dictionary<string, string?> { ["field"] = ex.Field }
        };

        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        throw new McpException(json, McpErrorCode.InternalError);
    }
}

/// <summary>
/// JSON payload emitted in MCP tool error messages.
/// </summary>
internal sealed class StructuredErrorPayload
{
    /// <summary>Machine-readable error code (e.g. "Solution.ListFailed").</summary>
    [System.Text.Json.Serialization.JsonPropertyName("errorCode")]
    public string ErrorCode { get; init; } = "";

    /// <summary>Human-readable error description safe to display to users.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("userMessage")]
    public string UserMessage { get; init; } = "";

    /// <summary>Additional context key-value pairs, if present.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("context")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string?>? Context { get; init; }
}
