using System.ServiceModel;
using System.Xml;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Query.Execution;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Infrastructure.Errors;

/// <summary>
/// Says why a read failed, for a caller that must not see other internal errors: the daemon and the MCP server.
/// </summary>
public static class DataverseRefusal
{
    /// <summary>The most characters of Dataverse's text that are passed on. A plug-in can write any text into it.</summary>
    private const int MaxReasonLength = 2000;

    /// <summary>
    /// Dataverse's reason. Its text is about the query, its tables and columns; known secret keys are redacted from it,
    /// as the CLI does, and its length is limited.
    /// </summary>
    /// <param name="fault">The fault that Dataverse returned.</param>
    public static string Reason(FaultException<OrganizationServiceFault> fault)
    {
        ArgumentNullException.ThrowIfNull(fault);

        if (string.IsNullOrWhiteSpace(fault.Message))
            return $"Dataverse refused the request and gave no reason (error 0x{fault.Detail?.ErrorCode ?? 0:X8}).";

        var text = ConnectionStringRedactor.RedactExceptionMessage(fault.Message);
        return "Dataverse refused the request: " + (text.Length > MaxReasonLength ? text[..MaxReasonLength] + " (cut off)" : text);
    }

    /// <summary>
    /// The error of a failed FetchXML query that its author can act on; null for any other failure, whose text stays
    /// in the log.
    /// </summary>
    /// <param name="exception">What the query executor threw.</param>
    public static PpdsException? OfFetchXml(Exception exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is FaultException<OrganizationServiceFault> fault)
                return new PpdsException(ErrorCodes.Query.ExecutionFailed, Reason(fault), exception);
        }

        return exception switch
        {
            QueryExecutionException query => new PpdsException(query.ErrorCode, query.Message, query),
            XmlException xml => new PpdsException(ErrorCodes.Query.InvalidFetchXml, $"Invalid FetchXML: {xml.Message}", xml),
            ArgumentException { ParamName: "fetchXml" } argument => new PpdsException(ErrorCodes.Query.InvalidFetchXml,
                argument.Message.Replace(" (Parameter 'fetchXml')", "", StringComparison.Ordinal), argument),
            _ => null
        };
    }
}
