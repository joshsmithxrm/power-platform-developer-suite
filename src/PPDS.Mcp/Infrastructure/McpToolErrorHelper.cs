using System.ServiceModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using ModelContextProtocol;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Query.Execution;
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
        ex = ExceptionMapper.ForClient(ex);
        var payload = new StructuredErrorPayload
        {
            ErrorCode = ex.ErrorCode,
            UserMessage = ex.UserMessage,
            Context = ex.Context?.ToDictionary(k => k.Key, v => v.Value?.ToString())
        };

        return JsonSerializer.Serialize(payload, SerializerOptions);
    }

    /// <summary>
    /// Throws an <see cref="McpException"/> carrying a generic error description for
    /// non-PPDS exceptions. Avoids leaking internal exception messages to MCP clients.
    /// </summary>
    /// <param name="ex">The originating exception.</param>
    /// <exception cref="McpException">Always thrown.</exception>
    public static void ThrowStructuredError(Exception ex)
    {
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

        // The same code as in the CLI (#1672), without the exception's own text.
        var known = ExceptionMapper.ForClient(ex);
        var payload = new StructuredErrorPayload
        {
            ErrorCode = known?.Code ?? ErrorCodes.Operation.Internal,
            UserMessage = $"{known?.Message ?? "An internal error occurred."} See server logs for details."
        };

        var json = JsonSerializer.Serialize(payload, SerializerOptions);
        throw new McpException(json, McpErrorCode.InternalError);
    }

    /// <summary>
    /// For a tool that only reads: says why Dataverse refused the read, so an agent can correct its request or choose
    /// another way (#2357). <see cref="DataverseRefusal"/> words the reason, as for the
    /// daemon. A <see cref="PpdsException"/> keeps its code and message, and
    /// the reason follows. A query that PPDS did not send or read to its end keeps PPDS's account of it. Every other failure is reported as <see cref="ThrowStructuredError(Exception)"/> does.
    /// </summary>
    /// <param name="ex">The originating exception.</param>
    /// <param name="table">The table the caller named, for a tool that reads one table.</param>
    /// <exception cref="McpException">Always thrown.</exception>
    public static void ThrowReadError(Exception ex, string? table = null)
    {
        ThrowIfSignInIsNeeded(ex);

        // PPDS's own account of a query that it did not send or did not read to its end, such as a page after row
        // 50,000 of a query that Dataverse cuts there: the text says what happened and what to change.
        if (ex is QueryExecutionException query)
            ThrowStructuredError(new PpdsException(query.ErrorCode, QueryMessage(query), ex));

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
    /// The message of a query error for a client. Where it quotes Dataverse, the quote is the one that
    /// <see cref="DataverseRefusal"/> gives, and whatever else it holds loses record ids, stack traces and secrets.
    /// </summary>
    internal static string QueryMessage(QueryExecutionException query)
    {
        var message = DataverseRefusal.Message(new PpdsException(query.ErrorCode, query.Message, query));
        message = ConnectionStringRedactor.RedactExceptionMessage(StackTraceText.Replace(message, ""));
        return RecordIdText.Replace(message, "(id)");
    }

    // As in DataverseRefusal: Dataverse can add the stack trace of its own code to its text.
    private static readonly Regex StackTraceText = new(@"\r?\n[ \t]*at [^\s(]+\(.*", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex RecordIdText = new(@"\{?\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b\}?|\b[0-9a-f]{32}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The saved sign-in is missing or cannot be read and no window may open, or another account signed in: PPDS's own
    /// message says what to do.
    /// </summary>
    private static void ThrowIfSignInIsNeeded(Exception ex)
    {
        if (ExceptionMapper.FindSignInRefusal(ex) is { ErrorCode: { } code } refusal)
            ThrowStructuredError(new PpdsException(code, refusal.Message, ex));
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
