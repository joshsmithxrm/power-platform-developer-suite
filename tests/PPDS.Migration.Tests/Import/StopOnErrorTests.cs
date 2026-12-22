using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// Without <see cref="ImportOptions.ContinueOnError"/>, a rejected or unconfirmed row stops the import before the next
/// table (#2312), and the tables that were not started are counted and named. The real importer and bulk executor run
/// against a stand-in for Dataverse that records every request.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StopOnErrorTests
{
    private readonly FakeBulkDataverse _fake = new();
    private readonly Mock<IProgressReporter> _progress = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedRow_StopsLaterTiersUnlessToldToContinue(bool continueOnError)
    {
        _fake.FailingNames.Add("rejected");

        var result = await ImportAsync(continueOnError, [["account"], ["contact"], ["lead"]],
            Rows("account", "rejected"), Rows("contact", "c1", "c2"), Rows("lead", "l1"));

        WrittenTables().Should().Equal(continueOnError ? ["account", "contact", "lead"] : ["account"]);
        result.Success.Should().BeFalse();
        result.RecordsImported.Should().Be(continueOnError ? 3 : 0);
        result.RecordsNotAttempted.Should().Be(continueOnError ? 0 : 3);
        result.TiersProcessed.Should().Be(continueOnError ? 3 : 1);
        result.EntityResults.Should().HaveCount(3).And.OnlyContain(table => !table.OutcomeUncertain);
        Table(result, "contact").NotAttemptedCount.Should().Be(continueOnError ? 0 : 2);
        Table(result, "contact").Success.Should().Be(continueOnError);
        result.Errors.Should().ContainSingle("a row that was not sent is counted, not listed as rejected");

        var stops = result.Warnings.Where(w => w.Code == ImportWarningCodes.TablesNotStarted).ToList();
        if (continueOnError)
            stops.Should().BeEmpty();
        else
            stops.Should().ContainSingle().Which.Message.Should().Contain("(account)").And.EndWith("not written: contact, lead.");
        _progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(e => e.Message != null && e.Message.Contains("were not written: contact, lead"))),
            continueOnError ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task UnconfirmedRow_StopsLaterTiers()
    {
        _fake.BeforeAnswer = (_, _) => throw new TimeoutException("Response lost");

        var result = await ImportAsync(false, [["account"], ["contact"]], Rows("account", "a1"), Rows("contact", "c1"));

        WrittenTables().Should().Equal("account");
        result.RecordsUnconfirmed.Should().Be(1);
        result.RecordsNotAttempted.Should().Be(1);
        Table(result, "account").OutcomeUncertain.Should().BeTrue();
        Table(result, "contact").OutcomeUncertain.Should().BeFalse();
    }

    [Fact]
    public async Task NoFailure_WritesEveryTier()
    {
        var result = await ImportAsync(false, [["account"], ["contact"]], Rows("account", "a1"), Rows("contact", "c1"));

        WrittenTables().Should().Equal("account", "contact");
        result.Success.Should().BeTrue();
        result.TiersProcessed.Should().Be(2);
        result.Warnings.Should().NotContain(w => w.Code == ImportWarningCodes.TablesNotStarted);
    }

    [Fact]
    public async Task RejectedRow_StopsTablesOfTheSameTierThatHaveNotStarted()
    {
        _fake.FailingNames.Add("rejected");

        var result = await ImportAsync(false, [["account", "contact"]], Rows("account", "rejected"), Rows("contact", "c1"));

        WrittenTables().Should().Equal("account");
        result.RecordsNotAttempted.Should().Be(1);
        result.TiersProcessed.Should().Be(1);
    }

    [Fact]
    public async Task TablesNotStarted_CountFilteredAndSkippedRowsAsUsual()
    {
        _fake.FailingNames.Add("rejected");
        var filter = new Mock<IRecordFilter>();
        filter.Setup(f => f.CanHandle("contact")).Returns(true);
        filter.Setup(f => f.ShouldSkip(It.IsAny<Entity>(), It.IsAny<ImportContext>()))
            .Returns((Entity row, ImportContext _) => (string)row["name"] == "filtered");

        var result = await ImportAsync(false, [["account"], ["contact"], ["lead"]], [filter.Object],
            skipped: "lead", Rows("account", "rejected"), Rows("contact", "c1", "filtered"), Rows("lead", "l1"));

        WrittenTables().Should().Equal("account");
        (Table(result, "contact").NotAttemptedCount, Table(result, "contact").SkippedCount).Should().Be((1, 1));
        (Table(result, "lead").NotAttemptedCount, Table(result, "lead").SkippedCount).Should().Be((0, 1));
        result.RecordsNotAttempted.Should().Be(1);
        result.Warnings.Single(w => w.Code == ImportWarningCodes.TablesNotStarted).Message.Should().EndWith("not written: contact.");
    }

    [Fact]
    public async Task WaitingLookupToARowThatWasNotSent_IsNotWrittenAndIsReported()
    {
        // The first account is written. Its contact waits for the deferred update, but contact is never started.
        _fake.PerRecordFaults = true;
        _fake.FailingNames.Add("rejected");
        var accounts = Rows("account", "a1", "rejected");
        var contacts = Rows("contact", "c1");
        accounts[0]["primarycontactid"] = new EntityReference("contact", contacts[0].Id);

        var result = await ImportAsync(false, [["account"], ["contact"]], accounts, contacts);

        WrittenTables().Should().Equal("account");
        _fake.Requests.OfType<UpdateMultipleRequest>().Should().BeEmpty();
        result.UnresolvedLookupFailures.Should().Be(1);
        result.Errors.Should().Contain(e => e.RecordId == accounts[0].Id && e.Message.Contains("primarycontactid"));
    }

    private List<string> WrittenTables() =>
        _fake.Requests.OfType<UpsertMultipleRequest>().Select(r => r.Targets.EntityName).Distinct().ToList();

    private static EntityImportResult Table(ImportResult result, string name) =>
        result.EntityResults.Single(table => table.EntityLogicalName == name);

    private static List<Entity> Rows(string table, params string[] names) =>
        names.Select(name => new Entity(table, Guid.NewGuid()) { ["name"] = name }).ToList();

    private Task<ImportResult> ImportAsync(bool continueOnError, string[][] tiers, params List<Entity>[] tables) =>
        ImportAsync(continueOnError, tiers, [], skipped: null, tables);

    private async Task<ImportResult> ImportAsync(
        bool continueOnError, string[][] tiers, IRecordFilter[] filters, string? skipped, params List<Entity>[] tables)
    {
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities = tables.Select(rows => new EntitySchema
                {
                    LogicalName = rows[0].LogicalName,
                    PrimaryIdField = rows[0].LogicalName + "id",
                    ImportMode = rows[0].LogicalName == skipped ? ImportMode.Skip : null
                }).ToList()
            },
            EntityData = tables.ToDictionary(rows => rows[0].LogicalName, rows => (IReadOnlyList<Entity>)rows)
        };
        var plan = new ExecutionPlan
        {
            Tiers = tiers.Select((names, i) => new ImportTier { TierNumber = i, Entities = names }).ToList(),
            DeferredFields = new Dictionary<string, IReadOnlyList<string>> { ["account"] = ["primarycontactid"] }
        };

        var schemaValidator = new Mock<ISchemaValidator>();
        schemaValidator
            .Setup(v => v.LoadTargetFieldMetadataAsync(
                It.IsAny<IEnumerable<string>>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FieldMetadataCollection(new Dictionary<string, Dictionary<string, FieldValidity>>()));
        schemaValidator
            .Setup(v => v.DetectMissingColumns(It.IsAny<MigrationData>(), It.IsAny<FieldMetadataCollection>()))
            .Returns(new SchemaMismatchResult(new Dictionary<string, List<string>>()));
        schemaValidator
            .Setup(v => v.ShouldIncludeField(
                It.IsAny<string>(), It.IsAny<ImportMode>(),
                It.IsAny<IReadOnlyDictionary<string, FieldValidity>?>(), out It.Ref<string?>.IsAny))
            .Returns(true);

        var executor = _fake.CreateExecutor();
        var prober = new BulkOperationProber(executor);
        var importer = new TieredImporter(
            _fake.Pool.Object, executor, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(),
            Mock.Of<IExecutionPlanBuilder>(), schemaValidator.Object,
            new DeferredFieldProcessor(_fake.Pool.Object, prober), new RelationshipProcessor(_fake.Pool.Object), prober,
            recordFilters: filters, pluginStepManager: Mock.Of<IPluginStepManager>());

        return await importer.ImportAsync(data, plan,
            new ImportOptions { Mode = ImportMode.Upsert, ContinueOnError = continueOnError, MaxParallelEntities = 1 }, _progress.Object);
    }
}
