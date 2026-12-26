using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

/// <summary>
/// Columns of joined tables: every value Dataverse returns has a column, and <see cref="QueryColumn.EffectiveName"/>
/// is the key of its value (#2456).
/// </summary>
[Trait("Category", "PlanUnit")]
public class QueryExecutorJoinedTableTests
{
    /// <summary>
    /// Answers as seen in a real environment. A joined table without an alias is called by its name and its place among
    /// the joined tables, in the order they are written; an exists link counts and a link inside a filter does not.
    /// The value of each column is <c>table.column</c>.
    /// </summary>
    private sealed class FakeServer
    {
        private static readonly string[] AllColumns = ["name", "phone"];

        public List<string> Sent { get; } = [];

        /// <summary>Columns that are empty in the row of this page (from 1), which Dataverse leaves out.</summary>
        public Dictionary<int, string[]> Empty { get; } = [];

        public int Pages { get; init; } = 1;

        public EntityCollection Answer(string fetchXml)
        {
            Sent.Add(fetchXml);
            var entity = XDocument.Parse(fetchXml).Root!.Element("entity")!;
            var row = new Entity("account", Guid.NewGuid());
            foreach (var (key, value) in Values(entity, prefix: null))
            {
                row[key] = value;
            }

            var links = Links(entity).ToList();
            for (var i = 0; i < links.Count; i++)
            {
                var alias = links[i].Attribute("alias")?.Value;
                foreach (var (key, value) in Values(links[i], string.IsNullOrEmpty(alias) ? $"{links[i].Attribute("name")!.Value}{i + 1}" : alias))
                {
                    row[key] = value;
                }
            }

            foreach (var name in Empty.GetValueOrDefault(Sent.Count, []))
            {
                Assert.True(row.Attributes.Remove(name));
            }

            return new EntityCollection([row]) { EntityName = "account", MoreRecords = Sent.Count < Pages, PagingCookie = $"cookie {Sent.Count}" };
        }

        private static IEnumerable<XElement> Links(XElement parent)
            => parent.Elements("link-entity").SelectMany(link => Links(link).Prepend(link));

        private static IEnumerable<(string Key, object Value)> Values(XElement table, string? prefix)
        {
            var name = table.Attribute("name")!.Value;
            var columns = table.Elements("attribute").Select(a => (Name: a.Attribute("name")!.Value, Alias: a.Attribute("alias")?.Value)).ToList();
            if (columns.Count == 0 && table.Element("all-attributes") != null)
            {
                columns = AllColumns.Select(column => (column, (string?)null)).ToList();
            }

            foreach (var (column, alias) in columns)
            {
                var value = $"{name}.{column}";
                yield return !string.IsNullOrEmpty(alias) ? (alias, new AliasedValue(name, column, value))
                    : prefix is null ? (column, value)
                    : ($"{prefix}.{column}", new AliasedValue(name, column, value));
            }
        }

        public QueryExecutor Executor()
        {
            var client = new Mock<IPooledClient>();
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((QueryBase query, CancellationToken _) => Answer(((FetchExpression)query).Query));
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((OrganizationRequest request, CancellationToken _) => TableDescriptions.AnswerIfAsked(request) ?? new RetrieveMultipleResponse
                {
                    Results = { ["EntityCollection"] = Answer(((FetchExpression)((RetrieveMultipleRequest)request).Query).Query) }
                });
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
            return new QueryExecutor(pool.Object);
        }
    }

    private const string Name = "<attribute name='name'/>";

    private static string Link(string table, string content = Name, string attributes = "")
        => $"<link-entity name='{table}' from='{table}id' to='x' {attributes}>{content}</link-entity>";

    private static string Fetch(string content) => $"<fetch><entity name='account'>{content}</entity></fetch>";

    /// <summary>The columns and their values in the last row, as a table would show them.</summary>
    private static string[] Shown(QueryResult result)
        => result.Columns.Select(c => $"{c.EffectiveName}={result.Records[^1].GetValueOrDefault(c.EffectiveName)?.Value ?? "(empty)"}").ToArray();

    public static TheoryData<string, string[]> Queries() => new()
    {
        // With an alias: a column that the main table has too, and one that it has not.
        { Name + Link("contact", Name + "<attribute name='phone'/>", "alias='c'"), ["name=account.name", "c.name=contact.name", "c.phone=contact.phone"] },
        // Without one, or with an empty one.
        { Name + Link("contact"), ["name=account.name", "contact1.name=contact.name"] },
        { Name + Link("contact", attributes: "alias=''"), ["name=account.name", "contact1.name=contact.name"] },
        // The same table twice, with one joined to the first of them.
        { Name + Link("contact", Name + Link("team")) + Link("contact"),
            ["name=account.name", "contact1.name=contact.name", "team2.name=team.name", "contact3.name=contact.name"] },
        // What Dataverse counts: a table that has an alias or only filters rows, but no link inside a filter.
        { $"{Name}<filter>{Link("task", "", "link-type='any'")}</filter>{Link("team", "", "link-type='exists'")}{Link("lead", attributes: "alias='l'")}{Link("contact")}",
            ["name=account.name", "l.name=lead.name", "contact3.name=contact.name"] },
        // Every column of a joined table.
        { Name + Link("contact", "<all-attributes/>", "alias='c'"), ["name=account.name", "c.name=contact.name", "c.phone=contact.phone"] },
        { Name + Link("contact", "<all-attributes/>"), ["name=account.name", "contact1.name=contact.name", "contact1.phone=contact.phone"] },
        // Dataverse returns only the named columns of a table that has both.
        { Name + Link("contact", Name + "<all-attributes/>", "alias='c'"), ["name=account.name", "c.name=contact.name"] },
        // Every column of the main table.
        { "<all-attributes/>" + Link("contact"), ["accountid=*", "contact1.name=contact.name", "name=account.name", "phone=account.phone"] },
        // A column's own alias replaces the table's.
        { Name + Link("contact", "<attribute name='name' alias='who'/>", "alias='c'"), ["name=account.name", "who=contact.name"] },
        { "<attribute name='name' alias=''/>" + Link("contact", "<attribute name='name' alias='who'/>"), ["name=account.name", "who=contact.name"] },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task EveryColumnHasItsValue(string content, string[] expected)
    {
        foreach (var options in new[] { null, new QueryExecutionOptions { BypassPlugins = true } })
        {
            var result = await new FakeServer().Executor().ExecuteFetchXmlAsync(Fetch(content), null, null, false, options);

            Assert.Equal(expected, Shown(result).Select(shown => shown.StartsWith("accountid=", StringComparison.Ordinal) ? "accountid=*" : shown));
        }
    }

    [Fact]
    public async Task ATableWithAllColumns_KeepsItsNameApartFromTheColumn()
    {
        var result = await new FakeServer().Executor().ExecuteFetchXmlAsync(Fetch(Name + Link("contact", "<all-attributes/>")), null, null, false);

        var phone = Assert.Single(result.Columns, c => c.LogicalName == "phone");
        Assert.Equal(("contact1", "contact"), (phone.LinkedEntityAlias, phone.LinkedEntityName));
    }

    [Fact]
    public async Task AnAliasThatTheQueryUses_IsNotGivenToAnotherTable()
    {
        // Dataverse itself refuses this query, because it would call the second table contact2 too.
        var result = await new FakeServer().Executor().ExecuteFetchXmlAsync(
            Fetch(Link("lead", attributes: "alias='contact2'") + Link("contact")), null, null, false);

        Assert.Equal(["contact2.name=lead.name", "contact3.name=contact.name"], Shown(result));
    }

    [Theory]
    [InlineData("<fetch><entity name='account'><attribute name='name'/><link-entity name='contact' from='contactid' to='b'/></entity></fetch>")]
    [InlineData("<fetch aggregate='true'><entity name='account'><link-entity name='contact' from='a' to='b'><attribute name='name' alias='n' groupby='true'/></link-entity></entity></fetch>")]
    public async Task ATableThatNeedsNoAlias_IsSentAsWritten(string fetchXml)
    {
        var server = new FakeServer();

        await server.Executor().ExecuteFetchXmlAsync(fetchXml, null, null, false);

        Assert.True(XNode.DeepEquals(XElement.Parse(fetchXml), XElement.Parse(Assert.Single(server.Sent))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public async Task OnSeveralPages_AColumnFirstSeenLater_IsAddedAndTheOthersStay(int? pageWithPhone)
    {
        var server = new FakeServer { Pages = 3 };
        for (var page = 1; page <= 3; page++)
        {
            server.Empty[page] = page == pageWithPhone ? [] : ["contact1.phone"];
        }

        var result = await server.Executor().ExecuteFetchXmlAllPagesAsync(Fetch(Name + Link("contact", "<all-attributes/>")));

        string[] expected = ["name=account.name", "contact1.name=contact.name"];
        Assert.Equal(pageWithPhone is null ? expected : [.. expected, "contact1.phone=contact.phone"], Shown(result));
        Assert.Equal(3, result.Records.Count);
        Assert.All(server.Sent, sent => Assert.Contains("alias=\"contact1\"", sent));
    }
}
