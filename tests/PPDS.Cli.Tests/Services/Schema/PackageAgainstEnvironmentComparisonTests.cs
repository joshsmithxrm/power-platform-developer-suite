using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.Services.Schema;
using PPDS.Cli.Services.Schema.Models;
using PPDS.Cli.Services.Schema.Snapshots;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using PPDS.Migration.Schema;
using Xunit;

namespace PPDS.Cli.Tests.Services.Schema;

/// <summary>
/// A data package is compared with an environment through the real schema generator, writer, reader, loaders and
/// comparison. Only the metadata answers are faked.
/// </summary>
public class PackageAgainstEnvironmentComparisonTests
{
    [Theory]
    [InlineData("id")]
    [InlineData("lookup")]
    [InlineData("anylookup")]
    [InlineData("customer")]
    [InlineData("owner")]
    [InlineData("choices")]
    [InlineData("float")]
    [InlineData("string")]
    [InlineData("picklist")]
    [InlineData("required")]
    public async Task EnvironmentThePackageCameFrom_HasNoDifferences(string kind)
    {
        AttributeMetadata column = kind switch
        {
            "id" => Column(new UniqueIdentifierAttributeMetadata(), "new_orderid", AttributeRequiredLevel.SystemRequired),
            "lookup" => Lookup(AttributeTypeCode.Lookup, "account"),
            "anylookup" => Lookup(AttributeTypeCode.Lookup),
            "customer" => Lookup(AttributeTypeCode.Customer, "account", "contact"),
            "owner" => Lookup(AttributeTypeCode.Owner, "systemuser", "team"),
            "choices" => Column(new MultiSelectPicklistAttributeMetadata()),
            "float" => Column(new DoubleAttributeMetadata()),
            "string" => Column(new StringAttributeMetadata()),
            "picklist" => Column(new PicklistAttributeMetadata()),
            _ => Column(new StringAttributeMetadata(), level: AttributeRequiredLevel.ApplicationRequired)
        };

        var report = await CompareAsync(await ExportSchemaAsync(column), column);

        report.Differences.Select(d => d.Message).Should().BeEmpty();
    }

    [Fact]
    public async Task ColumnOfAnotherType_IsStillAnError()
    {
        var package = await ExportSchemaAsync(Column(new DoubleAttributeMetadata()));

        var report = await CompareAsync(package, Column(new StringAttributeMetadata()));

        report.Differences.Should().ContainSingle(d => d.Kind == DiffKind.TypeMismatch)
            .Which.Message.Should().Contain("source='double', target='string'");
    }

    [Fact]
    public async Task LookupThatLostOneOfItsTables_NamesOnlyThatTable()
    {
        var package = await ExportSchemaAsync(Lookup(AttributeTypeCode.Customer, "account", "contact"));

        var report = await CompareAsync(package, Lookup(AttributeTypeCode.Lookup, "account"));

        report.Differences.Should().ContainSingle()
            .Which.Message.Should().EndWith("targets missing in target: contact.");
    }

    [Theory]
    [InlineData("bool")]
    [InlineData("number")]
    [InlineData("optionsetvalue")]
    public async Task OtherNamesThatAnImportAccepts_MatchTheEnvironment(string type)
    {
        AttributeMetadata column = type switch
        {
            "bool" => Column(new BooleanAttributeMetadata()),
            "number" => Column(new IntegerAttributeMetadata()),
            _ => Column(new PicklistAttributeMetadata())
        };
        var package = await ExportSchemaAsync(column);
        package.Entities.Single().Fields.Single().Type = type;

        var report = await CompareAsync(package, column);

        report.Differences.Select(d => d.Message).Should().BeEmpty();
    }

    private static T Column<T>(T column, string name = "new_column", AttributeRequiredLevel level = AttributeRequiredLevel.None)
        where T : AttributeMetadata
    {
        column.LogicalName = name;
        column.SchemaName = name;
        column.RequiredLevel = new AttributeRequiredLevelManagedProperty(level);
        Set(column, nameof(column.IsValidForRead), true);
        Set(column, nameof(column.IsValidForCreate), true);
        Set(column, nameof(column.IsValidForUpdate), true);
        Set(column, nameof(column.IsCustomAttribute), true);
        return column;
    }

    private static LookupAttributeMetadata Lookup(AttributeTypeCode type, params string[] targets)
    {
        var column = Column(new LookupAttributeMetadata { Targets = targets });
        Set(column, nameof(column.AttributeType), type);
        return column;
    }

    private static async Task<MigrationSchema> ExportSchemaAsync(AttributeMetadata column)
    {
        var schema = await new DataverseSchemaGenerator(Pool(column)).GenerateAsync(["new_order"]);
        schema.Entities.Single().Fields.Should().ContainSingle("the column has to reach the package");
        return schema;
    }

    private static async Task<SchemaCompareReport> CompareAsync(MigrationSchema package, AttributeMetadata environmentColumn)
    {
        var path = Path.Combine(Path.GetTempPath(), $"schema-test-{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            await using (var entry = zip.CreateEntry("data_schema.xml").Open())
                await new CmtSchemaWriter().WriteAsync(package, entry);

            var source = await new DataPackageSnapshotLoader(path, new CmtSchemaReader()).LoadAsync();
            var target = await new EnvironmentSnapshotLoader(
                new DataverseMetadataQueryService(Pool(environmentColumn)), "env:test").LoadAsync(["new_order"]);
            return new SchemaComparisonService().Compare(source, target);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IDataverseConnectionPool Pool(AttributeMetadata column)
    {
        var table = new EntityMetadata { LogicalName = "new_order", SchemaName = "new_Order" };
        Set(table, nameof(table.PrimaryIdAttribute), "new_orderid");
        Set(table, nameof(table.PrimaryNameAttribute), "new_name");
        Set(table, nameof(table.Attributes), new[] { column });
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest request, CancellationToken _) => request switch
            {
                RetrieveEntityRequest => new RetrieveEntityResponse { Results = { ["EntityMetadata"] = table } },
                RetrieveAllEntitiesRequest => new RetrieveAllEntitiesResponse { Results = { ["EntityMetadata"] = new[] { table } } },
                _ => throw new NotSupportedException(request.RequestName)
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return pool.Object;
    }

    private static void Set(object target, string property, object value) =>
        target.GetType().GetProperty(property)!.SetValue(target, value);
}
