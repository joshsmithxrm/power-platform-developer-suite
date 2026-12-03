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
/// parse errors (1-based, header excluded), whichever batch it was sent in and however many rows before it failed
/// parsing (#1946). Runs <see cref="CsvDataLoader"/> over the real bulk executor and an in-process fake Dataverse.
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
        // Data rows (1-based, header excluded). Row 2 fails parsing, so the eight rows make seven records,
        // sent in batches of two: [rows 1,3] [rows 4,5] [rows 6,7] [row 8]. A blank line between rows 5 and 6
        // is skipped by the reader and, as for parse errors, not counted.
        File.WriteAllText(_csvPath,
            "name,count\n" +
            "r0,1\n" +     // row 1, batch 1
            "bad,x\n" +    // row 2, not a number: parse error
            "r1,3\n" +     // row 3, batch 1 (fails, so batch 1 fails)
            "r2,4\n" +     // row 4, batch 2
            "r3,5\n" +     // row 5, batch 2
            "\n" +
            "r4,6\n" +     // row 6, batch 3 (fails)
            "r5,7\n" +     // row 7, batch 3
            "r6,8\n");     // row 8, batch 4, the last (fails)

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

        result.Errors.Where(e => e.ErrorCode == LoadErrorCodes.TypeCoercionFailed)
            .Select(e => e.RowNumber).Should().Equal(2);

        // Standard tables fail the whole request, so every row of a failing batch is reported.
        result.Errors.Where(e => e.ErrorCode == LoadErrorCodes.DataverseError)
            .Select(e => e.RowNumber).Should().BeEquivalentTo(new[] { 1, 3, 6, 7, 8 });

        result.SkippedCount.Should().Be(1);
        result.SuccessCount.Should().Be(2);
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
