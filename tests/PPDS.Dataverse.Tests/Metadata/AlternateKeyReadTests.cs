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

/// <summary>
/// A table's alternate keys are read (#1770). The fake answers as Dataverse was seen to: the keys are null unless the
/// request also asks for the columns.
/// </summary>
[Trait("Category", "Unit")]
public class AlternateKeyReadTests
{
    [Fact]
    public async Task GetKeys_ReturnsTheKeyWithItsColumnsAndIndexStatus()
    {
        var keys = await Service().GetKeysAsync("new_order");

        var key = keys.Should().ContainSingle().Subject;
        key.LogicalName.Should().Be("new_codekey");
        key.KeyAttributes.Should().Equal("new_code");
        key.EntityKeyIndexStatus.Should().Be("Active");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetEntityWithKeys_ReturnsThem_AndTheColumnsOnlyWhenAsked(bool attributes)
    {
        var entity = await Service().GetEntityAsync("new_order", includeAttributes: attributes, includeRelationships: false, includeKeys: true);

        entity.Keys.Select(k => k.LogicalName).Should().Equal("new_codekey");
        entity.Attributes.Should().HaveCount(attributes ? 1 : 0);
    }

    [Fact]
    public async Task GetEntityWithoutKeysOrAttributes_DoesNotRequestTheColumns()
    {
        EntityFilters? requested = null;

        var entity = await Service(f => requested = f).GetEntityAsync("new_order", includeAttributes: false, includeRelationships: false, includeKeys: false, includePrivileges: false);

        requested.Should().Be(EntityFilters.Entity);
        entity.Keys.Should().BeEmpty();
    }

    private static DataverseMetadataQueryService Service(System.Action<EntityFilters>? onRequest = null)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns<OrganizationRequest, CancellationToken>((r, _) =>
            {
                var filters = ((RetrieveEntityRequest)r).EntityFilters;
                onRequest?.Invoke(filters);
                var table = new EntityMetadata { LogicalName = "new_order", SchemaName = "new_Order" };
                if (filters.HasFlag(EntityFilters.Attributes))
                {
                    var key = new EntityKeyMetadata { LogicalName = "new_codekey", SchemaName = "new_CodeKey", KeyAttributes = ["new_code"] };
                    Set(key, nameof(key.EntityKeyIndexStatus), EntityKeyIndexStatus.Active);
                    Set(table, nameof(table.Keys), new[] { key });
                    Set(table, nameof(table.Attributes), new AttributeMetadata[] { new StringAttributeMetadata { LogicalName = "new_code", SchemaName = "new_Code" } });
                }

                return Task.FromResult<OrganizationResponse>(new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = table } });
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new DataverseMetadataQueryService(pool.Object);
    }

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
