using System.ServiceModel;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.PluginTraces;

/// <summary>What the Plugin Traces screen reads: the list, its count and the steps the traces name.</summary>
[Trait("Category", "Unit")]
public sealed class PluginTraceListTests
{
    private readonly List<QueryBase> _sent = [];

    [Theory]
    [InlineData(2, 2, true)]   // As many as asked for: there may be more.
    [InlineData(2, 100, false)] // Fewer: these are all there are.
    public async Task ListAsync_SaysWhetherTheTotalIsKnown_WhenTheCountFails(int rows, int top, bool unknown)
    {
        var service = Service(query => query is FetchExpression
            ? throw new FaultException("The aggregate limit was exceeded")
            : new EntityCollection(Enumerable.Range(0, rows).Select(_ => new Entity("plugintracelog", Guid.NewGuid())).ToList()));

        var result = await service.ListAsync(top: top);

        result.TotalCount.Should().Be(rows);
        result.TotalIsUnknown.Should().Be(unknown);
        result.WasTruncated.Should().Be(unknown);
    }

    /// <summary>The number on the screen is the count's, and the traces are the list's: both must mean the same names.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListAsync_CountsWithTheNamesOfTheList(bool exact)
    {
        var service = Service(_ => new EntityCollection());

        await service.ListAsync(new PluginTraceFilter
        {
            TypeName = "Contoso.A_B",
            TypeNameContains = "50%[x]",
            MessageName = "Create",
            PrimaryEntity = "ppds_store",
            ExactNames = exact,
        });

        var list = _sent.OfType<QueryExpression>().Single().Criteria;
        var listed = list.Conditions.Concat(list.Filters.SelectMany(f => f.Conditions))
            .Select(c => $"{c.AttributeName} {(c.Operator == ConditionOperator.Equal ? "eq" : "like")} {c.Values[0]}");
        var counted = XDocument.Parse(_sent.OfType<FetchExpression>().Single().Query).Descendants("condition")
            .Select(c => $"{c.Attribute("attribute")!.Value} {c.Attribute("operator")!.Value} {c.Attribute("value")!.Value}").ToList();
        counted.Should().BeEquivalentTo(listed);
        counted.Should().Contain("typename like %50[%][[]x]%").And.Contain(exact ? "messagename eq Create" : "messagename like %Create%");
    }

    [Fact]
    public async Task GetStepsAsync_ReadsEachStepOnce_AndLeavesOutTheOnesThatAreGone()
    {
        var known = Guid.NewGuid();
        var service = Service(_ => new EntityCollection([new Entity("sdkmessageprocessingstep", known)
        {
            ["name"] = "Contoso: Create of account",
            ["stage"] = new OptionSetValue(10),
            ["rank"] = 3,
        }]));

        var steps = await service.GetStepsAsync([known, known, Guid.Empty, Guid.NewGuid()]);

        steps.Should().ContainSingle().Which.Value.Should().Be(
            new PluginTraceStep { Id = known, Name = "Contoso: Create of account", Stage = 10, Order = 3 });
        _sent.OfType<QueryExpression>().Single().Criteria.Conditions.Single().Values.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetStepsAsync_SplitsManyStepsOverSeveralQueries()
    {
        var ids = Enumerable.Range(0, 600).Select(_ => Guid.NewGuid()).ToList();
        var service = Service(_ => new EntityCollection());

        await service.GetStepsAsync(ids);

        _sent.Should().HaveCount(3);
        _sent.OfType<QueryExpression>().SelectMany(q => q.Criteria.Conditions.Single().Values).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task GetStepsAsync_ReadsNothingWithoutAStep()
    {
        (await Service(_ => new EntityCollection()).GetStepsAsync([])).Should().BeEmpty();
        _sent.Should().BeEmpty();
    }

    /// <summary>Reading traces does not imply reading steps. The list is still worth showing.</summary>
    [Fact]
    public async Task GetStepsAsync_SaysThatTheStepsCouldNotBeRead()
    {
        var service = Service(_ => throw new FaultException("Principal user is missing prvReadSdkMessageProcessingStep"));

        (await service.GetStepsAsync([Guid.NewGuid()])).Should().BeNull();
    }

    [Fact]
    public async Task GetStepsAsync_PassesACancellationOn()
    {
        var service = Service(_ => throw new OperationCanceledException());

        await service.Invoking(s => s.GetStepsAsync([Guid.NewGuid()])).Should().ThrowAsync<OperationCanceledException>();
    }

    private PluginTraceService Service(Func<QueryBase, EntityCollection> answer)
    {
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase query, CancellationToken _) =>
            {
                _sent.Add(query);
                return answer(query);
            });
        var pool = new Mock<IDataverseConnectionPool>();
        pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return new PluginTraceService(pool.Object, new InactiveFakeShakedownGuard(), NullLogger<PluginTraceService>.Instance);
    }
}
