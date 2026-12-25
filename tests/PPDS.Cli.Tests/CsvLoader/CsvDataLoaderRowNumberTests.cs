using PPDS.Cli.Infrastructure.Errors;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.CsvLoader;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Cli.Tests.CsvLoader;

/// <summary>
/// <c>data load</c> reports a record that Dataverse rejected at the CSV row it was read from, counted like the
/// refused cells (1-based, header excluded), whichever batch it was sent in (#1946). A file with a cell that cannot be
/// read is refused whole, so no row is missing among the records sent. Runs <see cref="CsvDataLoader"/> over the real bulk executor and an in-process fake Dataverse.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CsvDataLoaderRowNumberTests : IDisposable
{
    private readonly string _csvPath = Path.Combine(Path.GetTempPath(), $"ppds-load-rows-{Guid.NewGuid():N}.csv");

    public void Dispose()
    {
        if (File.Exists(_csvPath))
        {
            File.Delete(_csvPath);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task LoadAsync_RecordsRejectedInLaterBatches_ReportTheirCsvRow(int parallelism)
    {
        // Data rows (1-based, header excluded), sent in batches of two: [rows 1,2] [rows 3,4] [rows 5,6] [row 7].
        // A blank line between rows 4 and 5 is skipped by the reader and, as for refused cells, not counted.
        File.WriteAllText(_csvPath,
            "name,count\n" +
            "r0,1\n" +     // row 1, batch 1
            "r1,3\n" +     // row 2, batch 1 (fails, so batch 1 fails)
            "r2,4\n" +     // row 3, batch 2
            "r3,5\n" +     // row 4, batch 2
            "\n" +
            "r4,6\n" +     // row 5, batch 3 (fails)
            "r5,7\n" +     // row 6, batch 3
            "r6,8\n");     // row 7, batch 4, the last (fails)

        var fake = new FakeBulkDataverse(parallelism);
        fake.FailingNames.UnionWith(["r1", "r4", "r6"]);
        fake.OtherRequests = request => request is RetrieveEntityRequest
            ? new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = AccountMetadata() } }
            : throw new InvalidOperationException($"Unexpected request {request.RequestName}");

        var loader = new CsvDataLoader(fake.Pool.Object, fake.CreateExecutor());

        var result = await loader.LoadAsync(_csvPath, new CsvLoadOptions
        {
            EntityLogicalName = "account",
            BatchSize = 2
        });

        // Standard tables fail the whole request, so every row of a failing batch is reported.
        result.Errors.Where(e => e.ErrorCode == ErrorCodes.Data.RowRefused)
            .Select(e => e.RowNumber).Should().BeEquivalentTo(new[] { 1, 2, 5, 6, 7 });

        result.SkippedCount.Should().Be(0);
        result.SuccessCount.Should().Be(2);
    }

    /// <summary>A table without bulk requests, such as team, is loaded one record at a time (#2606).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadAsync_TableWithoutBulkRequests_WritesItsRowsAndReportsTheRefusedOne(bool continueOnError)
    {
        File.WriteAllText(_csvPath, "name,count\nr0,1\nr1,2\nr2,3\nr3,4\nr4,5\n");
        var fake = new FakeBulkDataverse { NoBulkMessageText = "UpsertMultiple is not enabled on the entity team" };
        fake.FailingNames.Add("r2");
        fake.OtherRequests = _ => new RetrieveEntityResponse { Results = new ParameterCollection { ["EntityMetadata"] = AccountMetadata() } };

        var result = await new CsvDataLoader(fake.Pool.Object, fake.CreateExecutor()).LoadAsync(_csvPath, new CsvLoadOptions
        {
            EntityLogicalName = "account", BatchSize = 2, ContinueOnError = continueOnError
        });

        result.Errors.Should().ContainSingle().Which.RowNumber.Should().Be(3);
        fake.WrittenNames.Should().Equal(continueOnError ? ["r0", "r1", "r3", "r4"] : ["r0", "r1"]);
        (result.SuccessCount, result.FailureCount, result.NotAttemptedCount).Should().Be(continueOnError ? (4, 1, 0) : (2, 1, 2));
    }

    private static EntityMetadata AccountMetadata()
    {
        var metadata = new EntityMetadata { LogicalName = "account" };
        typeof(EntityMetadata).GetProperty(nameof(EntityMetadata.Attributes))!.SetValue(metadata, new AttributeMetadata[]
        {
            new StringAttributeMetadata { LogicalName = "name" },
            new IntegerAttributeMetadata { LogicalName = "count" }
        });
        return metadata;
    }
}
