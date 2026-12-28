using System.Collections.Concurrent;
using System.ServiceModel;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Migration.Analysis;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Migration.Tests.Import;

/// <summary>
/// Records with columns that the file marks as empty, through the real bulk code and against a table that keeps its rows:
/// a create of an existing id is refused, and a new row without a value for the yes/no column gets its default.
/// </summary>
[Trait("Category", "Unit")]
public class EmptyOnCreateBulkTests
{
    private const string Table = "account";
    private const int DuplicateKey = unchecked((int)0x80040237);

    private readonly Dictionary<Guid, bool?> _flags = [];
    private readonly HashSet<Guid> _hidden = [];
    private readonly ConcurrentQueue<ImportResult> _reports = new();
    private int _creates;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExistingRecords_AreNeverCleared_AlsoIfTheUserCannotSeeThem(bool continueOnError)
    {
        var rows = Rows(450);
        foreach (var index in new[] { 3, 9, 250 }) _flags[rows[index].Id] = true;
        foreach (var index in new[] { 9, 250 }) _hidden.Add(rows[index].Id);

        var result = await ImportAsync(rows, continueOnError);

        new[] { 3, 9, 250 }.Select(index => _flags[rows[index].Id]).Should().OnlyContain(flag => flag == true);
        result.Success.Should().BeFalse("the records that the user cannot see are refused");
        if (!continueOnError) return;

        result.Errors.Select(error => (error.RecordIndex, error.RecordId)).Should()
            .BeEquivalentTo([((int?)9, (Guid?)rows[9].Id), (250, rows[250].Id)]);
        _flags.Should().HaveCount(450);
        _flags.Values.Count(flag => flag == null).Should().Be(447);
        result.EntityResults.Should().ContainSingle().Which.Should().Match<EntityImportResult>(
            r => r.SuccessCount == 448 && r.FailureCount == 2);
    }

    [Fact]
    public async Task LostAnswer_AndTheSameImportAgain_CreateEachRecordOnce()
    {
        var rows = Rows(450);
        var answers = 0;

        await ImportAsync(rows, true, fake => fake.BeforeReply = request =>
        {
            if (request is CreateMultipleRequest && Interlocked.Increment(ref answers) == 3)
                throw new HttpRequestException("lost", new IOException("reset"));
        });
        answers.Should().BeGreaterThanOrEqualTo(3);
        var again = await ImportAsync(rows, true);

        again.Success.Should().BeTrue();
        _creates.Should().Be(450);
        _flags.Values.Should().OnlyContain(flag => flag == null);
    }

    [Fact]
    public async Task CancelledWhileAskingWhichRecordsExist_CountsTheTableAsNotAttempted()
    {
        using var cancellation = new CancellationTokenSource();

        var import = () => ImportAsync(Rows(5), true, cancelOnQuery: cancellation);

        await import.Should().ThrowAsync<OperationCanceledException>();
        _flags.Should().BeEmpty();
        _reports.Should().ContainSingle().Which.EntityResults.Should().ContainSingle()
            .Which.Should().Match<EntityImportResult>(r => r.EntityLogicalName == Table && r.NotAttemptedCount == 5 && r.SuccessCount == 0);
    }

    private async Task<ImportResult> ImportAsync(
        Entity[] rows, bool continueOnError, Action<FakeBulkDataverse>? setup = null, CancellationTokenSource? cancelOnQuery = null)
    {
        var fake = new FakeBulkDataverse(4)
        {
            OtherRequests = request => request is RetrieveEntityRequest columns
                ? Columns(columns.LogicalName) : throw new InvalidOperationException(request.RequestName),
            BeforeAnswer = (request, _) =>
            {
                lock (_flags)
                {
                    if (request is CreateMultipleRequest create)
                    {
                        if (create.Targets.Entities.Any(row => _flags.ContainsKey(row.Id)))
                            throw new FaultException<OrganizationServiceFault>(Duplicate(), new FaultReason("Cannot insert duplicate key."));
                        foreach (var row in create.Targets.Entities) Write(row);
                    }
                    else if (request is UpsertMultipleRequest upsert)
                    {
                        foreach (var row in upsert.Targets.Entities) Write(row);
                    }
                }

                return Task.CompletedTask;
            },
            SingleWriteFault = row =>
            {
                lock (_flags)
                {
                    if (_flags.ContainsKey(row.Id)) return Duplicate();
                    Write(row);
                    return null;
                }
            }
        };
        fake.Pool.Setup(p => p.ExecuteAsync(It.IsAny<RetrieveMultipleRequest>(), It.IsAny<CancellationToken>()))
            .Returns((OrganizationRequest request, CancellationToken token) =>
            {
                cancelOnQuery?.Cancel();
                token.ThrowIfCancellationRequested();
                var ids = ((QueryExpression)((RetrieveMultipleRequest)request).Query).Criteria.Conditions.Single().Values.Cast<Guid>();
                var seen = ids.Where(id => _flags.ContainsKey(id) && !_hidden.Contains(id)).Select(id => new Entity(Table, id)).ToList();
                return Task.FromResult<OrganizationResponse>(
                    new RetrieveMultipleResponse { Results = { ["EntityCollection"] = new EntityCollection(seen) } });
            });
        setup?.Invoke(fake);

        var bulk = fake.CreateExecutor(4);
        var prober = new BulkOperationProber(bulk);
        var pool = fake.Pool.Object;
        var importer = new TieredImporter(pool, bulk, Mock.Of<ICmtDataReader>(), Mock.Of<IDependencyGraphBuilder>(), Mock.Of<IExecutionPlanBuilder>(),
            new SchemaValidator(pool), new DeferredFieldProcessor(pool, prober), new RelationshipProcessor(pool), prober);
        var data = new MigrationData
        {
            Schema = new MigrationSchema
            {
                Entities =
                [
                    new EntitySchema
                    {
                        LogicalName = Table, DisplayName = Table, PrimaryIdField = "accountid",
                        Fields = [new FieldSchema { LogicalName = "name" }, new FieldSchema { LogicalName = "flag" }]
                    }
                ]
            },
            EntityData = new Dictionary<string, IReadOnlyList<Entity>> { [Table] = rows },
            EmptyColumns = rows.ToDictionary(row => row, _ => (IReadOnlyList<string>)["flag"])
        };
        var progress = new Mock<IProgressReporter>();
        progress.As<IProgress<ImportResult>>().Setup(p => p.Report(It.IsAny<ImportResult>())).Callback((ImportResult r) => _reports.Enqueue(r));
        return await importer.ImportAsync(data, new ExecutionPlan { Tiers = [new ImportTier { TierNumber = 0, Entities = [Table] }] },
            new ImportOptions { ContinueOnError = continueOnError }, progress.Object, cancelOnQuery?.Token ?? default);
    }

    private void Write(Entity row)
    {
        if (_flags.TryAdd(row.Id, true)) _creates++;
        if (row.Contains("flag")) _flags[row.Id] = row.GetAttributeValue<bool?>("flag");
    }

    private static OrganizationServiceFault Duplicate() => new() { ErrorCode = DuplicateKey, Message = "Cannot insert duplicate key." };

    private static Entity[] Rows(int count) =>
        Enumerable.Range(0, count).Select(i => new Entity(Table, Guid.NewGuid()) { ["name"] = "n" + i }).ToArray();

    private static RetrieveEntityResponse Columns(string table)
    {
        AttributeMetadata[] columns =
        [
            new StringAttributeMetadata { LogicalName = "name" },
            new BooleanAttributeMetadata { LogicalName = "flag", DefaultValue = true }
        ];
        foreach (var column in columns)
        {
            Set(column, nameof(column.IsValidForCreate), true);
            Set(column, nameof(column.IsValidForUpdate), true);
        }

        var metadata = new EntityMetadata { LogicalName = table, TableType = "Standard" };
        Set(metadata, nameof(metadata.Attributes), columns);
        return new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = metadata } };
    }

    private static void Set(object target, string property, object value) => target.GetType().GetProperty(property)!.SetValue(target, value);
}
