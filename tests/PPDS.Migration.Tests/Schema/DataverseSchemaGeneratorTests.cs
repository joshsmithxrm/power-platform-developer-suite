using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Migration.Schema;
using Xunit;

namespace PPDS.Migration.Tests.Schema;

/// <summary>#2117: which columns a generated schema has, when an export file has no format for some of them.</summary>
[Trait("Category", "Unit")]
public class DataverseSchemaGeneratorTests
{
    [Fact]
    public async Task Choices_GetTheTypeOfTheConfigurationMigrationTool()
    {
        var (schema, messages) = await GenerateAsync(new SchemaGeneratorOptions());

        schema.Entities.Single().Fields.Single(f => f.LogicalName == "new_colours").Type.Should().Be("optionsetvaluecollection");
        messages.Should().NotContain(m => m.Contains("new_colours"));
    }

    [Fact]
    public async Task ColumnsAnExportCannotHold_AreLeftOut_AndNamed()
    {
        var (schema, messages) = await GenerateAsync(new SchemaGeneratorOptions());

        schema.Entities.Single().Fields.Select(f => f.LogicalName).Should().BeEquivalentTo("new_name", "new_colours");
        messages.Should().ContainSingle(m => m.StartsWith("Warning: left out of the schema"))
            .Which.Should().Contain("new_test.new_photo (image)").And.Contain("new_test.new_to (activity parties)");
    }

    [Fact]
    public async Task ColumnAnExportCannotHold_AskedForByName_IsRefused()
    {
        var act = async () => await GenerateAsync(
            new SchemaGeneratorOptions { IncludeAttributes = new[] { "new_name", "NEW_PHOTO" } });

        (await act.Should().ThrowAsync<NotSupportedException>()).Which.Message.Should().Contain("new_test.new_photo (image)");
    }

    [Fact]
    public async Task ColumnAnExportCannotHold_LeftOutByTheCaller_IsNotReported()
    {
        var (_, messages) = await GenerateAsync(
            new SchemaGeneratorOptions { ExcludeAttributes = new[] { "new_photo", "new_to" } });

        messages.Should().NotContain(m => m.StartsWith("Warning"));
    }

    private static async Task<(MigrationSchema Schema, List<string> Messages)> GenerateAsync(SchemaGeneratorOptions options)
    {
        var partyList = new LookupAttributeMetadata { LogicalName = "new_to" };
        Set(partyList, nameof(AttributeMetadata.AttributeType), AttributeTypeCode.PartyList);
        var columns = new AttributeMetadata[]
        {
            new StringAttributeMetadata { LogicalName = "new_name" },
            new MultiSelectPicklistAttributeMetadata { LogicalName = "new_colours" },
            new ImageAttributeMetadata { LogicalName = "new_photo" },
            partyList
        };
        foreach (var column in columns)
        {
            Set(column, nameof(AttributeMetadata.IsCustomAttribute), true);
            Set(column, nameof(AttributeMetadata.IsValidForRead), true);
            Set(column, nameof(AttributeMetadata.IsValidForCreate), true);
            Set(column, nameof(AttributeMetadata.IsValidForUpdate), true);
        }

        var table = new EntityMetadata { LogicalName = "new_test" };
        Set(table, nameof(EntityMetadata.Attributes), columns);
        var response = new RetrieveEntityResponse();
        response.Results["EntityMetadata"] = table;

        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(response);
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>())).ReturnsAsync(response);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        var messages = new List<string>();
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.IsAny<ProgressEventArgs>())).Callback<ProgressEventArgs>(e => messages.Add(e.Message ?? ""));

        var schema = await new DataverseSchemaGenerator(pool.Object)
            .GenerateAsync(new[] { "new_test" }, options, progress.Object, CancellationToken.None);
        return (schema, messages);
    }

    private static void Set(object metadata, string property, object value)
    {
        var type = metadata.GetType();
        while (type.GetProperty(property, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly) is null)
            type = type.BaseType!;
        type.GetProperty(property)!.SetValue(metadata, value);
    }
}
