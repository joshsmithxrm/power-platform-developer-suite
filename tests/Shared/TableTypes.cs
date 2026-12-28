using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Dataverse.Pooling;

namespace PPDS.Tests.Shared;

/// <summary>Answers the question an import and a copy ask first: what type each of their tables has (#45).</summary>
internal static class TableTypes
{
    /// <summary>Every table is a standard one, except where <paramref name="typeOf"/> says otherwise.</summary>
    /// <param name="pool">The mocked environment.</param>
    /// <param name="typeOf">The type by logical name. Null leaves the table out of the answer, as Dataverse does for one it does not have.</param>
    public static Mock<IDataverseConnectionPool> AnswerTableTypes(
        this Mock<IDataverseConnectionPool> pool, Func<string, string?>? typeOf = null)
    {
        pool.Setup(p => p.ExecuteAsync(It.IsAny<RetrieveMetadataChangesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) =>
                Answer((RetrieveMetadataChangesRequest)request, typeOf ?? (_ => "Standard")));
        return pool;
    }

    private static RetrieveMetadataChangesResponse Answer(RetrieveMetadataChangesRequest request, Func<string, string?> typeOf)
    {
        var tables = new EntityMetadataCollection();
        foreach (var name in (string[])request.Query.Criteria.Conditions.Single().Value)
        {
            if (typeOf(name) is { } type)
                tables.Add(new EntityMetadata { LogicalName = name, TableType = type });
        }
        return new RetrieveMetadataChangesResponse { Results = { ["EntityMetadata"] = tables } };
    }
}
