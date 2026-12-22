using System;
using System.Linq;
using System.Text.Json;
using PPDS.Dataverse.Query.Execution;

namespace PPDS.Dataverse.Query;

/// <summary>
/// Turns an error from the Dataverse SQL (TDS) endpoint into an error code and a message for the user.
/// </summary>
/// <remarks>
/// The endpoint reports every refusal with the same number (40000) and a JSON message followed by request details,
/// so the stage at which it failed and the text are what tell the cases apart.
/// </remarks>
internal static class TdsError
{
    /// <summary>The number SqlClient gives a command that ran longer than its timeout.</summary>
    private const int TimeoutNumber = -2;

    /// <summary>
    /// Builds the exception for a failure.
    /// </summary>
    /// <param name="number">The SQL error number.</param>
    /// <param name="message">The error text as the endpoint or SqlClient reported it.</param>
    /// <param name="connecting">True when the failure happened while opening the connection.</param>
    /// <param name="inner">The original exception.</param>
    internal static QueryExecutionException Create(int number, string message, bool connecting, Exception? inner = null)
    {
        var text = ReadText(message);

        if (text.Contains("prvAllowTDSAccess", StringComparison.OrdinalIgnoreCase))
        {
            return new QueryExecutionException(
                QueryErrorCode.TdsConnectionFailed,
                "Your account may not run SQL in this environment. An administrator can add the privilege " +
                "'Allow user to access TDS endpoint' to one of your security roles. FetchXML queries still work.",
                inner);
        }

        if (connecting || SaysEndpointIsOff(text))
        {
            return new QueryExecutionException(
                QueryErrorCode.TdsConnectionFailed,
                $"Could not connect to the Dataverse SQL (TDS) endpoint: {text} " +
                "The endpoint may be switched off for this environment ('Enable TDS endpoint' in the environment's " +
                $"product features), a firewall may block port {TdsQueryExecutor.TdsPort}, or a query that was just " +
                "cancelled is still holding the endpoint; then it answers again after a minute or so. FetchXML queries still work.",
                inner);
        }

        if (number == TimeoutNumber)
        {
            return new QueryExecutionException(
                QueryErrorCode.ExecutionFailed,
                "The query took too long and was stopped. Select fewer columns or rows, or add a WHERE condition.",
                inner);
        }

        return new QueryExecutionException(
            QueryErrorCode.ExecutionFailed,
            $"Dataverse did not run the query: {text}",
            inner);
    }

    /// <summary>
    /// Takes the readable text out of an endpoint message such as
    /// <c>{"Message":"Invalid column name 'x'."}</c> followed by request id and time lines.
    /// </summary>
    internal static string ReadText(string message)
    {
        var lines = (message ?? string.Empty)
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0
                && !line.StartsWith("RequestId:", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("Time:", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var text = string.Join(" ", lines);

        if (text.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                if (json.RootElement.TryGetProperty("Message", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    text = value.GetString()!.Trim();
                }
            }
            catch (JsonException)
            {
                // Not the JSON form after all: keep the text as reported.
            }
        }

        if (text.Length == 0)
        {
            return "no reason was given.";
        }

        return text[^1] is '.' or '!' or '?' ? text : text + ".";
    }

    private static bool SaysEndpointIsOff(string text) =>
        text.Contains("TDS", StringComparison.OrdinalIgnoreCase)
        && (text.Contains("disabled", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not enabled", StringComparison.OrdinalIgnoreCase));
}
