using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Cli.CsvLoader;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Progress;
using Xunit;
using static PPDS.Cli.Tests.Services.Data.ColumnValueTestSupport;

namespace PPDS.Cli.Tests.CsvLoader;

/// <summary>
/// An empty cell is not sent, and Dataverse then fills a choice or yes/no column that has a default in a new record.
/// <c>data load</c> says so and still sends the row as it is.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CsvDataLoaderCreateDefaultTests : IDisposable
{
    private const string Table = "test_widget";

    private readonly string _path = Path.GetTempFileName();
    private readonly List<Entity> _sent = [];

    public void Dispose() => File.Delete(_path);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyCellsInColumnsWithADefault_AreCountedAndNamedInOneWarning(bool dryRun)
    {
        var result = await LoadAsync("test_name,test_kind,test_flag,test_plain\na,1,true,\nb,,true,1\nc,2,,\nd,,,\n", dryRun: dryRun);

        Assert.True(result.Success);
        Assert.Equal("3 of 4 row(s) have no value for one or more of test_kind, test_flag. " +
            "A record that is created gets the columns' defaults there.", Assert.Single(result.Warnings));
        if (!dryRun)
        {
            Assert.Equal(["test_name"], _sent[3].Attributes.Keys); // sent as before
        }
    }

    /// <summary><c>data load</c> prints only the first ten warnings, so this one must not come after the others.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWarning_ComesBeforeTheOthers(bool dryRun)
    {
        var unknown = string.Join(",", Enumerable.Range(1, 11).Select(i => $"nosuch{i}"));

        var result = await LoadAsync($"test_name,test_flag,{unknown}\na,,{new string(',', 10)}\n", dryRun: dryRun, skipUnmapped: true);

        Assert.True(result.Warnings.Count > 10, $"{result.Warnings.Count} warning(s)");
        Assert.StartsWith("1 of 1 row(s) have no value for test_flag. ", result.Warnings[0]);
    }

    [Theory]
    [InlineData("test_name,test_plain,test_none\na,,\n")] // choices without a default
    [InlineData("test_name,test_kind,test_flag\na,1,false\nb,2,true\n")] // every row has the values
    [InlineData("test_name\na\n")] // the file does not have the columns
    public async Task NothingThatDataverseFills_GivesNoWarning(string csv)
    {
        var result = await LoadAsync(csv);

        Assert.NotEmpty(_sent);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData(0, 1, 0)] // the only row that was written existed already
    [InlineData(null, null, 0, false)] // nothing says whether it existed
    [InlineData(0, 1, 1, false)] // the other row may have been created
    public async Task WarningIsLeftOut_OnlyWhenNoRecordCanBeNew(int? created, int? updated, int unconfirmed, bool silent = true)
    {
        var result = await LoadAsync("test_name,test_flag\na,\nb,\n", new BulkOperationResult
        {
            SuccessCount = 1,
            FailureCount = 1,
            CreatedCount = created,
            UpdatedCount = updated,
            Errors = [new BulkOperationError { Index = 1, Message = "x", IsUnconfirmed = unconfirmed > 0 }]
        });

        Assert.Equal(unconfirmed, result.UnconfirmedCount);
        if (silent)
        {
            Assert.Empty(result.Warnings);
        }
        else
        {
            Assert.StartsWith("2 of 2 row(s) have no value for test_flag. ", Assert.Single(result.Warnings));
        }
    }

    private async Task<LoadResult> LoadAsync(string csv, BulkOperationResult? answer = null, bool dryRun = false, bool skipUnmapped = false)
    {
        await File.WriteAllTextAsync(_path, csv);
        AttributeMetadata[] columns =
        [
            Text("test_name"),
            WithDefault(Choice("test_kind", 1, 2), 2),
            WithDefault(Choice("test_none", 1, 2), -1),
            Choice("test_plain", 1, 2),
            YesNo("test_flag"),
        ];
        var bulk = new Mock<IBulkOperationExecutor>(MockBehavior.Strict);
        bulk.Setup(b => b.UpsertMultipleAsync(Table, It.IsAny<IEnumerable<Entity>>(), It.IsAny<BulkOperationOptions?>(),
                It.IsAny<DataverseClientOptions?>(), It.IsAny<IProgress<ProgressSnapshot>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IEnumerable<Entity> entities, BulkOperationOptions? _, DataverseClientOptions? _,
                IProgress<ProgressSnapshot>? _, CancellationToken _) =>
            {
                _sent.AddRange(entities);
                return answer ?? new BulkOperationResult { SuccessCount = _sent.Count, CreatedCount = _sent.Count, UpdatedCount = 0 };
            });

        return await new CsvDataLoader(PoolWithColumns(Table, columns).Object, bulk.Object)
            .LoadAsync(_path, new CsvLoadOptions { EntityLogicalName = Table, DryRun = dryRun, SkipUnmapped = skipUnmapped });
    }

    private static PicklistAttributeMetadata WithDefault(PicklistAttributeMetadata column, int value)
    {
        column.DefaultFormValue = value;
        return column;
    }
}
