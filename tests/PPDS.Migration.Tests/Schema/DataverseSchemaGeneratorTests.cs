using System.ServiceModel;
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

    [Theory]
    [InlineData(null)]
    [InlineData("new_contract")]
    public async Task FileColumns_AreLeftOut_AndNamed_EvenWhenAskedForByName(string? asked)
    {
        var options = new SchemaGeneratorOptions { IncludeAttributes = asked == null ? null : new[] { "new_name", asked } };

        var (schema, messages) = await GenerateAsync(options, FileColumn());

        schema.Entities.Single().Fields.Select(f => f.LogicalName).Should().NotContain("new_contract");
        messages.Should().ContainSingle(m => m.Contains("file column(s) left out of the schema"))
            .Which.Should().StartWith("Warning: 1 file column(s)").And.EndWith(": new_test.new_contract");
    }

    [Fact]
    public async Task FileColumn_LeftOutByTheCaller_IsNotReported()
    {
        var (_, messages) = await GenerateAsync(new SchemaGeneratorOptions { ExcludeAttributes = new[] { "new_contract" } }, FileColumn());

        messages.Should().NotContain(m => m.Contains("new_contract") && m.StartsWith("Warning"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ColumnNameThatNoTableHas_IsWarnedAbout(bool include)
    {
        var names = new[] { "NEW_NAME", "new_nmae" };
        var options = include
            ? new SchemaGeneratorOptions { IncludeAttributes = names }
            : new SchemaGeneratorOptions { ExcludeAttributes = names };

        var (_, messages) = await GenerateAsync(options);

        messages.Should().ContainSingle(m => m.StartsWith("Warning: ignored in the columns to"))
            .Which.Should().Contain(include ? "columns to include" : "columns to exclude")
            .And.EndWith(": new_nmae");
    }

    private static FileAttributeMetadata FileColumn() => new() { LogicalName = "new_contract" };

    private static FaultException<OrganizationServiceFault> Fault(int code) => new(new OrganizationServiceFault { ErrorCode = code, Message = "refused" }, "refused");

    [Theory]
    [InlineData(unchecked((int)0x80040217))] // the table does not exist
    [InlineData(unchecked((int)0x80040220))] // the user may not read it
    public async Task ATableThatDataverseRefuses_IsLeftOut_AndNamed(int code)
    {
        var schema = await GenerateTwoAsync(Fault(code));

        schema.Entities.Select(e => e.LogicalName).Should().Equal("account");
        var left = schema.EntitiesNotRead.Should().ContainSingle().Which;
        left.LogicalName.Should().Be("new_test");
        left.DoesNotExist.Should().Be(code == unchecked((int)0x80040217));
        left.Error.Should().BeOfType<FaultException<OrganizationServiceFault>>();
    }

    public static TheoryData<Exception> NotAboutTheTable() => new()
    {
        new HttpRequestException("The connection was lost."),
        new TimeoutException(),
        new TaskCanceledException(),
        Fault(unchecked((int)0x80072322)), // too many requests
        Fault(unchecked((int)0x80044151)), // the database did not answer in time
        new FaultException("something else"),
    };

    // A schema without the table would look complete, and so would the migration made with it (#2507).
    [Theory]
    [MemberData(nameof(NotAboutTheTable), DisableDiscoveryEnumeration = true)]
    public async Task AFailureThatSaysNothingAboutTheTable_EndsTheGeneration(Exception failure)
    {
        var act = () => GenerateTwoAsync(failure);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
    }

    /// <summary>Generates the schema of <c>account</c>, which can be read, and <c>new_test</c>, which fails.</summary>
    private static async Task<MigrationSchema> GenerateTwoAsync(Exception failure)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((OrganizationRequest request, CancellationToken _) =>
            {
                var name = ((RetrieveEntityRequest)request).LogicalName;
                if (name == "new_test") return Task.FromException<OrganizationResponse>(failure);
                var response = new RetrieveEntityResponse();
                response.Results["EntityMetadata"] = new EntityMetadata { LogicalName = name };
                return Task.FromResult<OrganizationResponse>(response);
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        return await new DataverseSchemaGenerator(pool.Object).GenerateAsync(new[] { "account", "new_test" });
    }

    private static async Task<(MigrationSchema Schema, List<string> Messages)> GenerateAsync(
        SchemaGeneratorOptions options, params AttributeMetadata[] more)
    {
        var partyList = new LookupAttributeMetadata { LogicalName = "new_to" };
        Set(partyList, nameof(AttributeMetadata.AttributeType), AttributeTypeCode.PartyList);
        var columns = new AttributeMetadata[]
        {
            new StringAttributeMetadata { LogicalName = "new_name" },
            new MultiSelectPicklistAttributeMetadata { LogicalName = "new_colours" },
            new ImageAttributeMetadata { LogicalName = "new_photo" },
            partyList
        }.Concat(more).ToArray();
        foreach (var column in columns)
        {
            Set(column, nameof(AttributeMetadata.IsCustomAttribute), true);
            Set(column, nameof(AttributeMetadata.IsValidForRead), true);
            // Dataverse reports a file column as read-only.
            Set(column, nameof(AttributeMetadata.IsValidForCreate), column is not FileAttributeMetadata);
            Set(column, nameof(AttributeMetadata.IsValidForUpdate), column is not FileAttributeMetadata);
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
