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

/// <summary>The default option of a choice column is marked when the columns of a table are read.</summary>
[Trait("Category", "Unit")]
public class ChoiceDefaultReadTests
{
    [Theory]
    [InlineData(false, 2, new[] { 2 })]
    [InlineData(true, 2, new[] { 2 })]
    [InlineData(false, null, new int[0])]
    [InlineData(false, -1, new int[0])] // -1 is Dataverse's "no default", also when an option has that value
    public async Task GetAttributes_MarksOnlyTheDefaultOption(bool choices, int? defaultValue, int[] expected)
    {
        var options = new OptionSetMetadata { IsGlobal = false };
        foreach (var value in new[] { -1, 1, 2 })
            options.Options.Add(new OptionMetadata(new Label($"Option {value}", 1033), value));
        EnumAttributeMetadata column = choices ? new MultiSelectPicklistAttributeMetadata() : new PicklistAttributeMetadata();
        column.LogicalName = "new_size";
        column.SchemaName = "new_Size";
        column.OptionSet = options;
        column.DefaultFormValue = defaultValue;

        var read = (await Service(column).GetAttributesAsync("new_order")).Single();

        read.Options!.Select(o => o.Value).Should().Equal(-1, 1, 2);
        read.Options!.Where(o => o.IsDefault).Select(o => o.Value).Should().Equal(expected);
    }

    private static DataverseMetadataQueryService Service(AttributeMetadata column)
    {
        var table = new EntityMetadata { LogicalName = "new_order", SchemaName = "new_Order" };
        table.GetType().GetProperty(nameof(table.Attributes))!.SetValue(table, new[] { column });
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = table } });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new DataverseMetadataQueryService(pool.Object);
    }
}
