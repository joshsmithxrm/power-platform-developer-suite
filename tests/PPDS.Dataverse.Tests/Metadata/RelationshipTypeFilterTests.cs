using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Dataverse.Tests.Metadata;

/// <summary>The type filter of the relationship list: an unknown type is refused, not answered with "none".</summary>
[Trait("Category", "Unit")]
public class RelationshipTypeFilterTests
{
    [Theory]
    [InlineData("one-to-many")]
    [InlineData("OneToMny")]
    public async Task UnknownType_IsRefusedWithTheAcceptedSpellings(string type)
    {
        var read = () => Service().GetRelationshipsAsync("new_order", type);

        (await read.Should().ThrowAsync<ArgumentException>()).Which.Message.Should()
            .Be($"Unknown relationship type '{type}'. Use OneToMany, ManyToOne or ManyToMany.");
    }

    [Theory]
    [InlineData("OneToMany", 1, 0, 0)]
    [InlineData("onetomany", 1, 0, 0)]
    [InlineData("ManyToOne", 0, 1, 0)]
    [InlineData("ManyToMany", 0, 0, 1)]
    [InlineData(null, 1, 1, 1)]
    [InlineData(" ", 1, 1, 1)]
    public async Task KnownTypeOrNone_ReturnsTheRelationships(string? type, int oneToMany, int manyToOne, int manyToMany)
    {
        var found = await Service().GetRelationshipsAsync("new_order", type);

        found.OneToMany.Should().HaveCount(oneToMany);
        found.ManyToOne.Should().HaveCount(manyToOne);
        found.ManyToMany.Should().HaveCount(manyToMany);
    }

    private static DataverseMetadataQueryService Service()
    {
        var table = new EntityMetadata { LogicalName = "new_order", SchemaName = "new_Order" };
        Set(table, nameof(table.OneToManyRelationships), new[] { new OneToManyRelationshipMetadata { SchemaName = "new_order_line" } });
        Set(table, nameof(table.ManyToOneRelationships), new[] { new OneToManyRelationshipMetadata { SchemaName = "new_account_order" } });
        Set(table, nameof(table.ManyToManyRelationships), new[] { new ManyToManyRelationshipMetadata { SchemaName = "new_order_tag", Entity1LogicalName = "new_order", Entity2LogicalName = "new_tag" } });
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = table } });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new DataverseMetadataQueryService(pool.Object);
    }

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
