using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Export;

/// <summary>
/// #47: a schema filter selects the same records however it is written and however the table is read. A filter that
/// cannot be applied exactly stops the export before any query: before, an encoded query was nested inside the
/// generated one, and an empty filter exported the whole table.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "47")]
public sealed class ParallelExporterSchemaFilterTests : IDisposable
{
    private const string Active = "<condition attribute=\"statecode\" operator=\"eq\" value=\"0\" />";
    private const string Region = "<condition attribute=\"region\" operator=\"in\"><value>north</value><value>south</value></condition>";
    private const string Alpha = "<condition attribute=\"name\" operator=\"eq\" value=\"alpha\" />";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-filter-47-" + Guid.NewGuid().ToString("N"));
    private readonly List<Entity> _accounts = [];
    private readonly List<XDocument> _queries = [];
    private int _poolAccesses;

    public ParallelExporterSchemaFilterTests()
    {
        Directory.CreateDirectory(_directory);
        var random = new Random(47);
        var bytes = new byte[16];
        foreach (var name in new[] { "alpha", "beta" })
        foreach (var region in new[] { "north", "south", "west" })
        foreach (var state in new[] { "0", "1" })
        for (var i = 0; i < 3; i++)
        {
            random.NextBytes(bytes);
            _accounts.Add(new Entity("account", new Guid(bytes)) { ["name"] = name, ["region"] = region, ["statecode"] = state });
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>What is inside the filter element of the schema file, and the records it must select.</summary>
    public static TheoryData<string, string> Accepted()
    {
        var nested = $"<filter type=\"and\">{Region}<filter type=\"or\">{Alpha}{Active}</filter></filter>";
        var fetch = $"<fetch distinct=\"false\" mapping=\"logical\"><entity name=\"account\"><attribute name=\"name\" /><order attribute=\"name\" />{nested}</entity></fetch>";
        return new TheoryData<string, string>
        {
            { nested, "nested" },
            { Encode(nested), "nested" },
            { fetch, "nested" },
            { Encode(fetch), "nested" },
            { $"<!-- both groups apply --><filter>{Region}</filter><filter type=\"or\">{Alpha}{Active}</filter>", "nested" },
            // The example in the issue: a fetch with line breaks and no filter type.
            { Encode($"\n  <fetch>\n    <entity name=\"account\">\n      <filter>\n        {Active}\n      </filter>\n    </entity>\n  </fetch>\n"), "active" },
            // Conditions written directly in the schema's own filter element.
            { Active, "active" },
        };
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public async Task EveryFormAndEveryWayOfReading_SelectsTheSameRecords(string content, string selection)
    {
        var expected = _accounts.Where(a => selection == "active"
            ? Is(a, "statecode", "0")
            : !Is(a, "region", "west") && (Is(a, "name", "alpha") || Is(a, "statecode", "0"))).Select(a => a.Id).Order().ToArray();
        Assert.InRange(expected.Length, 1, _accounts.Count - 1);

        foreach (var (options, minimumQueries) in new[]
        {
            (new ExportOptions { PageLevelParallelism = 1 }, 1),
            (new ExportOptions { PageLevelParallelism = 4 }, 4),
            (new ExportOptions { MaxRecordsPerEntity = 1000 }, 1)
        })
        {
            _queries.Clear();
            var (result, written) = await ExportAsync(SchemaXml($"<filter>{content}</filter>"), options);

            Assert.True(result.Success, string.Join("; ", result.Errors.Select(e => e.Message)));
            Assert.Equal(expected, written!.EntityData["account"].Select(a => a.Id).Order());
            Assert.True(_queries.Count >= minimumQueries);
            Assert.All(_queries, q => Assert.Empty(q.Root!.Descendants("fetch")));
        }
    }

    [Fact]
    public async Task TypeOfTheSchemasOwnFilterElement_IsKept()
    {
        var (result, written) = await ExportAsync(SchemaXml($"<filter type=\"or\">{Alpha}{Active}</filter>"), new ExportOptions());

        Assert.True(result.Success);
        Assert.Equal(_accounts.Count(a => Is(a, "name", "alpha") || Is(a, "statecode", "0")), written!.EntityData["account"].Count);
    }

    [Fact]
    public async Task SchemaWithoutFilter_ExportsEveryRecord()
    {
        var (result, written) = await ExportAsync(SchemaXml(""), new ExportOptions());

        Assert.True(result.Success);
        Assert.Equal(_accounts.Count, written!.EntityData["account"].Count);
    }

    public static TheoryData<string, string> Refused() => new()
    {
        { "", "it is empty" },
        { " \n ", "it is empty" },
        { "<!-- Optional FetchXML filter -->", "it is empty" },
        { "statecode eq 0", "text that is not part of a condition" },
        { Encode("<filter"), "not valid XML" },
        { "<filter />", "without conditions" },
        { $"<filter>{Active}<filter type=\"or\" /></filter>", "without conditions" },
        { $"<filter type=\"xor\">{Active}</filter>", "'xor' is not a filter type" },
        { $"<filter isquickfindfields=\"1\">{Active}</filter>", "'isquickfindfields' on <filter>" },
        { "<filter><condition operator=\"eq\" value=\"0\" /></filter>", "without a valid column name" },
        { "<filter><condition attribute=\"statecode\" value=\"0\" /></filter>", "has no operator" },
        { "<filter><condition attribute=\"region\" operator=\"in\" /></filter>", "has no values for 'in'" },
        { "<filter><condition attribute=\"name\" operator=\"eq\" value=\"a\"><value>b</value></condition></filter>", "more than one way" },
        { "<filter><condition attribute=\"name\" operator=\"eq\" value=\"a\" entityname=\"c\" /></filter>", "'entityname' on <condition>" },
        { $"<filter>{Active}</filter><link-entity name=\"contact\" from=\"parentcustomerid\" to=\"accountid\" />", "<link-entity> is not supported" },
        { Encode("<fetch />"), "one <entity>" },
        { Encode("<fetch><entity name=\"account\" /></fetch>"), "its query has no conditions" },
        { Encode("<fetch><entity name=\"account\"><filter /></entity></fetch>"), "without conditions" },
        { Encode($"<fetch><entity name=\"contact\"><filter>{Active}</filter></entity></fetch>"), "its query is on table 'contact'" },
        { Encode($"<fetch top=\"5\"><entity name=\"account\"><filter>{Active}</filter></entity></fetch>"), "the 'top' setting" },
        { Encode($"<fetch><entity name=\"account\"><filter>{Active}</filter><link-entity name=\"contact\" /></entity></fetch>"), "<link-entity> is not supported" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task FilterThatCannotBeApplied_StopsTheExportBeforeAnyQuery(string content, string reason)
    {
        foreach (var options in new[]
        {
            new ExportOptions { PageLevelParallelism = 1 },
            new ExportOptions { PageLevelParallelism = 4 },
            new ExportOptions { MaxRecordsPerEntity = 1000 }
        })
        {
            // A valid table comes first: it must not be read either.
            var (result, written) = await ExportAsync(SchemaXml("", $"<filter>{content}</filter>"), options);

            Assert.False(result.Success);
            var message = Assert.Single(result.Errors).Message;
            Assert.StartsWith("The schema filter of table 'account' cannot be used: ", message);
            Assert.Contains(reason, message);
            Assert.EndsWith("Nothing was exported.", message);
            Assert.Equal(0, _poolAccesses);
            Assert.Null(written);
            Assert.Equal(0, result.RecordsExported);
        }
    }

    // Only the first one was used, so the export held records that the second excludes.
    [Fact]
    public async Task SecondFilterOnATable_IsRefusedBeforeAnyQuery()
    {
        var schema = SchemaXml($"<filter><filter>{Region}</filter></filter><filter><filter>{Active}</filter></filter>");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ExportAsync(schema, new ExportOptions()));

        Assert.Equal("Table 'account' has more than one <filter> element in the schema. Put all its conditions in one.", ex.Message);
        Assert.Equal(0, _poolAccesses);
    }

    private static string Encode(string xml) => new XText(xml).ToString();

    private static bool Is(Entity row, string column, string value) => (string)row[column] == value;

    /// <summary>One table per filter. The last is account and any before it is contact, because a schema lists a table once.</summary>
    private static string SchemaXml(params string[] filters) => "<entities>" + string.Concat(filters.Select((filter, i) =>
    {
        var table = i == filters.Length - 1 ? "account" : "contact";
        return $"<entity name=\"{table}\" displayname=\"{table}\" primaryidfield=\"{table}id\" primarynamefield=\"name\">" +
            $"<fields><field name=\"{table}id\" type=\"guid\" primaryKey=\"true\" /></fields>{filter}</entity>";
    })) + "</entities>";

    private async Task<(ExportResult Result, MigrationData? Written)> ExportAsync(string schemaXml, ExportOptions options)
    {
        MigrationData? written = null;
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>())).ReturnsAsync((QueryBase q) => Answer(q));
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => Answer(q));
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { Interlocked.Increment(ref _poolAccesses); return client.Object; });
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Callback<MigrationData, string, IProgressReporter?, CancellationToken>((data, _, _, _) => written = data)
            .Returns(Task.CompletedTask);

        var schemaPath = Path.Combine(_directory, "schema.xml");
        await File.WriteAllTextAsync(schemaPath, schemaXml);
        var result = await new ParallelExporter(pool.Object, new CmtSchemaReader(), writer.Object)
            .ExportAsync(schemaPath, Path.Combine(_directory, "data.zip"), options);
        return (result, written);
    }

    /// <summary>Answers a query as Dataverse does: every filter directly in the entity applies, and unknown content fails.</summary>
    private EntityCollection Answer(QueryBase query)
    {
        var xml = XDocument.Parse(((FetchExpression)query).Query);
        if (xml.Root!.Attribute("aggregate") != null)
            return new EntityCollection();
        lock (_queries) _queries.Add(xml);

        var content = xml.Root.Element("entity")!.Elements().Where(e => e.Name != "attribute").ToList();
        return new EntityCollection(_accounts.Where(row => content.All(e => Matches(row, e))).ToList());
    }

    private static bool Matches(Entity row, XElement element)
    {
        if (element.Name == "filter")
        {
            return (string?)element.Attribute("type") == "or"
                ? element.Elements().Any(e => Matches(row, e))
                : element.Elements().All(e => Matches(row, e));
        }

        if (element.Name != "condition")
            throw new InvalidOperationException($"Unexpected <{element.Name}> in the query.");
        var column = (string)element.Attribute("attribute")!;
        var value = (string?)element.Attribute("value");
        return (string)element.Attribute("operator")! switch
        {
            "eq" => (string)row[column] == value,
            "in" => element.Elements("value").Any(v => v.Value == (string)row[column]),
            "ge" => new SqlGuid(row.Id).CompareTo(new SqlGuid(value!)) >= 0,
            "lt" => new SqlGuid(row.Id).CompareTo(new SqlGuid(value!)) < 0,
            var other => throw new InvalidOperationException($"Unexpected operator {other}.")
        };
    }
}
