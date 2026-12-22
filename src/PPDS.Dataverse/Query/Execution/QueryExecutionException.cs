using System;
using System.Collections.Generic;

namespace PPDS.Dataverse.Query.Execution;

/// <summary>
/// Exception thrown when a query fails, with a structured error code.
/// </summary>
/// <remarks>
/// <para>
/// This exception lives in the Dataverse layer (which cannot reference PPDS.Cli).
/// The CLI's <c>ExceptionMapper</c> recognizes <see cref="QueryExecutionException"/>
/// and maps it to the corresponding <c>PpdsException</c> with the proper
/// <c>ErrorCodes.Query.*</c> code.
/// </para>
/// <para>
/// Error codes use the same <c>Query.*</c> prefix as <c>ErrorCodes.Query</c> in PPDS.Cli
/// so they match when mapped. See <see cref="QueryErrorCode"/> for constants.
/// </para>
/// </remarks>
public class QueryExecutionException : InvalidOperationException
{
    /// <summary>
    /// Structured error code for programmatic handling.
    /// Uses the <c>Query.*</c> prefix (e.g., <c>"Query.ExecutionFailed"</c>).
    /// </summary>
    public string ErrorCode { get; }

    /// <summary>
    /// Creates a new query execution exception.
    /// </summary>
    /// <param name="errorCode">The structured error code (use <see cref="QueryErrorCode"/> constants).</param>
    /// <param name="message">Human-readable error message.</param>
    /// <param name="inner">Optional inner exception.</param>
    public QueryExecutionException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode ?? throw new ArgumentNullException(nameof(errorCode));
    }
}

/// <summary>
/// Structured error codes for query execution failures.
/// </summary>
/// <remarks>
/// These codes mirror the <c>ErrorCodes.Query.*</c> constants in PPDS.Cli
/// so the ExceptionMapper can translate them. They are duplicated here to
/// avoid a circular dependency (PPDS.Dataverse cannot reference PPDS.Cli).
/// </remarks>
public static class QueryErrorCode
{
    /// <summary>Query execution failed.</summary>
    public const string ExecutionFailed = "Query.ExecutionFailed";

    /// <summary>Query is incompatible with TDS Endpoint (it writes, for example).</summary>
    public const string TdsIncompatible = "Query.TdsIncompatible";

    /// <summary>TDS Endpoint connection failed (endpoint may be disabled on environment).</summary>
    public const string TdsConnectionFailed = "Query.TdsConnectionFailed";
}
