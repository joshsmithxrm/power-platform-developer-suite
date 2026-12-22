using System.ServiceModel;
using Microsoft.Xrm.Sdk;

namespace PPDS.Migration.Tests.Import;

internal static class LinkFaults
{
    /// <summary>What Dataverse answers when a link in the request already exists.</summary>
    internal static FaultException<OrganizationServiceFault> Exists() =>
        Fault(unchecked((int)0x80040237), "Cannot insert duplicate key.");

    internal static FaultException<OrganizationServiceFault> Fault(int code, string message) =>
        new(new OrganizationServiceFault { ErrorCode = code, Message = message }, new FaultReason(message));
}
