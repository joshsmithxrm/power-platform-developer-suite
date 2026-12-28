using System.ServiceModel;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using PPDS.Migration.Schema;
using Xunit;

namespace PPDS.Migration.Tests.Export;

/// <summary>
/// The schema PPDS itself generates, saved and read back, is exported from an environment whose intersect table
/// rejects a column it does not have, as Dataverse does.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ParallelExporterManyToManyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ppds-export-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    // an ordinary relationship: the link table's columns are named after the tables
    [InlineData("account", "accountid", "contact", "contactid", "accountid", "contactid")]
    // a table related to itself: Dataverse names the columns ...one and ...two
    [InlineData("account", "accountid", "account", "accountid", "accountidone", "accountidtwo")]
    // a system table related to itself with names of its own
    [InlineData("connectionrole", "connectionroleid", "connectionrole", "connectionroleid", "connectionroleid", "associatedconnectionroleid")]
    // an activity table: its id column is activityid, but the link table's column is named after the table
    [InlineData("campaignactivity", "activityid", "contact", "contactid", "campaignactivityid", "contactid")]
    public async Task GeneratedSchema_ExportsTheLinks(
        string table1, string id1, string table2, string id2, string column1, string column2)
    {
        var (source, target) = (Guid.NewGuid(), Guid.NewGuid());
        var rel = new ManyToManyRelationshipMetadata
        {
            SchemaName = "new_link", IntersectEntityName = "new_link",
            Entity1LogicalName = table1, Entity1IntersectAttribute = column1,
            Entity2LogicalName = table2, Entity2IntersectAttribute = column2
        };
        var ids = new Dictionary<string, string> { [table1] = id1, [table2] = id2 };

        var client = new Mock<IPooledClient>();
        OrganizationResponse Describe(OrganizationRequest request)
        {
            var name = ((RetrieveEntityRequest)request).LogicalName;
            var key = new AttributeMetadata[] { new UniqueIdentifierAttributeMetadata { LogicalName = ids[name] } };
            Set(key[0], "IsValidForRead", true);
            Set(key[0], "IsValidForCreate", true);
            Set(key[0], "IsPrimaryId", true);
            var metadata = new EntityMetadata { LogicalName = name };
            Set(metadata, "PrimaryIdAttribute", ids[name]);
            Set(metadata, "Attributes", key);
            Set(metadata, "ManyToManyRelationships", new[] { rel });
            var response = new RetrieveEntityResponse();
            response.Results["EntityMetadata"] = metadata;
            return response;
        }
        EntityCollection Read(QueryBase query)
        {
            var xml = XDocument.Parse(((FetchExpression)query).Query);
            if (xml.Root!.Attribute("aggregate") != null) return new EntityCollection();
            var entity = xml.Root.Element("entity")!;
            var name = (string)entity.Attribute("name")!;
            if (name != "new_link")
                return new EntityCollection(new[] { source, target }
                    .Select(id => new Entity(name, id) { [ids[name]] = id }).ToList());
            foreach (var asked in entity.Elements("attribute").Select(a => (string)a.Attribute("name")!))
            {
                if (asked == column1 || asked == column2) continue;
                var text = $"'new_link' entity doesn't contain attribute with Name = '{asked}'";
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault { ErrorCode = unchecked((int)0x80041103), Message = text }, text);
            }
            return new EntityCollection([new Entity("new_link", Guid.NewGuid()) { [column1] = source, [column2] = target }]);
        }
        client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrganizationRequest r, CancellationToken _) => Describe(r));
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>())).Returns((QueryBase q) => Task.Run(() => Read(q)));
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Task.Run(() => Read(q)));
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        // As "ppds data schema" does
        var generated = await new DataverseSchemaGenerator(pool.Object).GenerateAsync(new[] { table1, table2 }.Distinct());
        var schemaFile = Path.Combine(_dir, "schema.xml");
        await new CmtSchemaWriter().WriteAsync(generated, schemaFile);

        // As "ppds data export" does
        var output = Path.Combine(_dir, "data.zip");
        var result = await new ParallelExporter(pool.Object, new CmtSchemaReader(), new CmtDataWriter(), new JsonDataWriter())
            .ExportAsync(await new CmtSchemaReader().ReadAsync(schemaFile), output);

        result.Errors.Select(e => $"{e.EntityLogicalName}: {e.Message}").Should().BeEmpty();
        File.Exists(output).Should().BeTrue();
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(output);
        var link = data.RelationshipData[table1].Should().ContainSingle().Subject;
        link.SourceId.Should().Be(source);
        link.TargetIds.Should().Equal(target);
    }

    [Theory]
    [InlineData("accountid")]
    [InlineData("accountidone")]
    [InlineData("AccountIdTwo")]
    [InlineData(null)]
    public async Task SelfLink_WhateverTargetKeyTheSchemaNames_ReadsOneAsTheSource(string? targetKey)
    {
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        string? asked = null;
        Task<EntityCollection> Rows(QueryBase query)
        {
            var xml = ((FetchExpression)query).Query;
            if (xml.Contains("aggregate")) return Task.FromResult(new EntityCollection());
            if (!xml.Contains("new_link"))
                return Task.FromResult(new EntityCollection([new Entity("account", one) { ["accountid"] = one }]));
            asked = xml;
            return Task.FromResult(new EntityCollection([new Entity("new_link", Guid.NewGuid()) { ["accountidone"] = one, ["accountidtwo"] = two }]));
        }
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>())).Returns(Rows);
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns((QueryBase q, CancellationToken _) => Rows(q));
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        var schema = new MigrationSchema
        {
            Entities =
            [
                new EntitySchema
                {
                    LogicalName = "account", PrimaryIdField = "accountid",
                    Fields = [new FieldSchema { LogicalName = "accountid", Type = "guid", IsPrimaryKey = true }],
                    Relationships =
                    [
                        new RelationshipSchema
                        {
                            Name = "new_link", IntersectEntity = "new_link", IsManyToMany = true, IsReflexive = true,
                            Entity1 = "account", Entity2 = "account", TargetEntityPrimaryKey = targetKey
                        }
                    ]
                }
            ]
        };
        var output = Path.Combine(_dir, "data.zip");

        var result = await new ParallelExporter(pool.Object, new CmtSchemaReader(), new CmtDataWriter(), new JsonDataWriter())
            .ExportAsync(schema, output);

        result.Errors.Should().BeEmpty();
        asked.Should().Contain("\"accountidone\"").And.Contain("\"accountidtwo\"").And.NotContain("\"accountid\"");
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(output);
        var link = data.RelationshipData["account"].Should().ContainSingle().Subject;
        link.SourceId.Should().Be(one);
        link.TargetIds.Should().Equal(two);
    }

    private static void Set(object o, string property, object value)
    {
        const System.Reflection.BindingFlags own = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly;
        var type = o.GetType();
        while (type.GetProperty(property, own) is null) type = type.BaseType!;
        type.GetProperty(property, own)!.SetValue(o, value);
    }
}
