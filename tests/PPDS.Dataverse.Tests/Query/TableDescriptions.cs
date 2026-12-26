using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>What a stand-in for Dataverse answers when the query executor asks for a table's id column.</summary>
internal static class TableDescriptions
{
    /// <summary>The table's name followed by "id", as most tables have it.</summary>
    public static RetrieveEntityResponse Answer(RetrieveEntityRequest request)
    {
        var table = new EntityMetadata { LogicalName = request.LogicalName };
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.PrimaryIdAttribute))!.SetValue(table, request.LogicalName + "id");
        return new RetrieveEntityResponse { Results = { ["EntityMetadata"] = table } };
    }

    /// <summary>The answer when the request asks about a table, else null.</summary>
    public static OrganizationResponse? AnswerIfAsked(OrganizationRequest request)
        => request is RetrieveEntityRequest table ? Answer(table) : null;
}
