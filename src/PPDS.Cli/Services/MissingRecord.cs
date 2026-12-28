using System.ServiceModel;
using Microsoft.Xrm.Sdk;

namespace PPDS.Cli.Services;

/// <summary>Recognizes Dataverse's answer to a request that names a record that does not exist.</summary>
internal static class MissingRecord
{
    /// <summary>
    /// ObjectDoesNotExist, the code of that answer whatever the user's language. The words are no guide:
    /// a retrieve or delete of an unknown id says "Does Not Exist" in English, and other languages say it differently.
    /// </summary>
    internal const int ErrorCode = unchecked((int)0x80040217);

    /// <summary>Whether the request failed because its record does not exist.</summary>
    internal static bool IsReportedBy(Exception ex)
        => Cause(ex) is FaultException<OrganizationServiceFault> { Detail.ErrorCode: ErrorCode };

    /// <summary>
    /// The failure inside a neutral SDK wrapper. A timeout, cancellation, connection failure or already classified
    /// error is itself the outcome, even if its exception history includes an older "does not exist" fault.
    /// </summary>
    internal static Exception Cause(Exception ex)
    {
        while (ex.InnerException is { } inner &&
               (ex.GetType() == typeof(Exception) || ex.GetType() == typeof(InvalidOperationException) ||
                ex is System.Reflection.TargetInvocationException or AggregateException { InnerExceptions.Count: 1 }))
        {
            ex = inner;
        }

        return ex;
    }
}
