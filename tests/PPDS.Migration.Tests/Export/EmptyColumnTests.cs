using System.IO.Compression;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using Xunit;

namespace PPDS.Migration.Tests.Export;

/// <summary>Which columns an export marks as empty, and how the file holds that.</summary>
[Trait("Category", "Unit")]
public class EmptyColumnTests
{
    private const string Table = "new_thing";
    private readonly Mock<IPooledClient> _client = new();

    private static readonly MigrationSchema Schema = new()
    {
        Entities =
        [
            new EntitySchema
            {
                LogicalName = Table, DisplayName = Table, PrimaryIdField = "new_thingid",
                Fields = new[]
                    {
                        ("new_name", "string"), ("new_choice", "picklist"), ("new_cmtchoice", "optionsetvalue"), ("new_flag", "boolean"),
                        ("new_cmtflag", "bool"), ("new_secret", "boolean"), ("new_hidden", "picklist"), ("statecode", "state"),
                        ("statuscode", "status"), ("new_number", "integer")
                    }.Select(c => new FieldSchema { LogicalName = c.Item1, Type = c.Item2 }).ToList()
            }
        ]
    };

    [Fact]
    public async Task EmptyChoiceAndYesNoColumns_AreFound()
    {
        AnswerColumns();
        var empty = new Entity(Table, Guid.NewGuid()) { ["new_choice"] = null };
        var full = new Entity(Table, Guid.NewGuid())
        {
            ["new_choice"] = new OptionSetValue(1), ["new_cmtchoice"] = new OptionSetValue(1), ["new_flag"] = false, ["new_cmtflag"] = true
        };

        var found = await FindAsync(empty, full);

        // Not the secured and the unreadable column: no value came back, but there can be one.
        found.Should().ContainSingle().Which.Key.Should().BeSameAs(empty);
        found[empty].Should().Equal("new_choice", "new_cmtchoice", "new_flag", "new_cmtflag");
    }

    [Fact]
    public async Task ColumnsThatCannotBeRead_MarkNothing()
    {
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No answer"));

        (await FindAsync(new Entity(Table, Guid.NewGuid()))).Should().BeEmpty();
    }

    [Fact]
    public async Task File_KeepsTheMarks_AndTheFieldElementsAsTheyWere()
    {
        var marked = new Entity(Table, Guid.NewGuid()) { ["new_name"] = "a" };
        var plain = new Entity(Table, Guid.NewGuid()) { ["new_name"] = "b" };
        var data = new MigrationData
        {
            Schema = Schema,
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [Table] = [marked, plain] },
            EmptyColumns = new Dictionary<Entity, IReadOnlyList<string>> { [marked] = ["new_choice", "new_flag"] }
        };
        using var file = new MemoryStream();
        await new CmtDataWriter().WriteAsync(data, file);

        file.Position = 0;
        using (var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true))
        using (var xml = archive.GetEntry("data.xml")!.Open())
        {
            var records = XDocument.Load(xml).Descendants("record").ToArray();
            records[0].Attributes().Select(a => a.Name.LocalName).Should().Equal("id", "emptyFields");
            records[0].Attribute("emptyFields")!.Value.Should().Be("new_choice new_flag");
            records[0].Elements().Should().ContainSingle("an earlier version and Microsoft's tool read these").Which.Attribute("name")!.Value.Should().Be("new_name");
            records[1].Attributes().Select(a => a.Name.LocalName).Should().Equal("id");
        }

        file.Position = 0;
        var read = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(file);
        read.EmptyColumns.Should().ContainSingle().Which.Key.Id.Should().Be(marked.Id);
        read.EmptyColumns.Values.Single().Should().Equal("new_choice", "new_flag");
        read.EntityData[Table][0].Attributes.Keys.Should().Equal("new_name");
    }

    private Task<IReadOnlyDictionary<Entity, IReadOnlyList<string>>> FindAsync(params Entity[] rows)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        return new EmptyColumnFinder(pool.Object, null).FindAsync(
            Schema, new Dictionary<string, IReadOnlyList<Entity>> { [Table] = rows }, 1, CancellationToken.None);
    }

    private void AnswerColumns()
    {
        var columns = Schema.Entities[0].Fields.Select(f =>
        {
            var column = new BooleanAttributeMetadata { LogicalName = f.LogicalName, IsSecured = f.LogicalName == "new_secret" };
            Set(column, nameof(column.IsValidForRead), f.LogicalName != "new_hidden");
            return (AttributeMetadata)column;
        }).ToArray();
        var metadata = new EntityMetadata { LogicalName = Table };
        Set(metadata, nameof(metadata.Attributes), columns);
        _client.Setup(c => c.ExecuteAsync(It.IsAny<RetrieveEntityRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = metadata } });
    }

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
