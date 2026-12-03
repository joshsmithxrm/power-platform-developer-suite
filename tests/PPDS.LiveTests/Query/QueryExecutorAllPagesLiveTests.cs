using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Query;
using PPDS.LiveTests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace PPDS.LiveTests.Query;

/// <summary>
/// Read-only live check that <see cref="QueryExecutor.ExecuteFetchXmlAllPagesAsync(string, int?, System.Threading.CancellationToken)"/>
/// reads every row of a table larger than one 5,000-row page, and says when a cap stopped it (#1736).
/// It creates, updates and deletes nothing.
/// </summary>
/// <remarks>
/// The table is <c>PPDS_TEST_LARGE_TABLE</c> (default <c>solutioncomponent</c>). It must hold more than 5,000
/// rows and, because the reference count is a FetchXML aggregate, no more than 50,000 (the Dataverse
/// aggregate limit). The table's primary key must be named <c>&lt;table&gt;id</c>.
/// </remarks>
[Trait("Category", "Integration")]
public class QueryExecutorAllPagesLiveTests : LiveTestBase
{
    private const int PageSize = 5000;
    private readonly ITestOutputHelper _output;

    public QueryExecutorAllPagesLiveTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string LargeTable =>
        Environment.GetEnvironmentVariable("PPDS_TEST_LARGE_TABLE")?.Trim() is { Length: > 0 } table
            ? table
            : "solutioncomponent";

    [SkipIfNoClientSecret]
    public async Task ExecuteFetchXmlAllPagesAsync_ReturnsEveryRow_OfATableLargerThanOnePage()
    {
        var table = LargeTable;

        // Reference count from a FetchXML aggregate, sent straight through the SDK client:
        // none of PPDS's paging code is involved.
        long expected;
        using (var client = await LiveTestHelpers.CreateServiceClientAsync(Configuration))
        {
            var countFetch =
                $"<fetch aggregate='true'><entity name='{table}'>" +
                $"<attribute name='{table}id' alias='rowcount' aggregate='count' />" +
                "</entity></fetch>";
            var response = await client.RetrieveMultipleAsync(new FetchExpression(countFetch));
            expected = Convert.ToInt64(((AliasedValue)response.Entities[0]["rowcount"]).Value);
        }

        _output.WriteLine($"{table}: aggregate count {expected}");
        expected.Should().BeGreaterThan(PageSize,
            $"this scenario needs a table with more than {PageSize} rows; set PPDS_TEST_LARGE_TABLE to one");

        using var source = await LiveTestHelpers.CreateConnectionSourceAsync(Configuration, "AllPagesLive");
        using var pool = LiveTestHelpers.CreateConnectionPool(new[] { source });
        var executor = new QueryExecutor(pool);
        var fetch = $"<fetch><entity name='{table}'><attribute name='{table}id' /></entity></fetch>";

        // Default: no cap, every page.
        var all = await executor.ExecuteFetchXmlAllPagesAsync(fetch);
        _output.WriteLine($"ExecuteFetchXmlAllPagesAsync (no cap): {all.Count} rows, MoreRecords={all.MoreRecords}, last page {all.PageNumber}");

        all.Count.Should().Be((int)expected);
        all.MoreRecords.Should().BeFalse();
        all.Records.Select(r => r[$"{table}id"].Value).Distinct().Count().Should().Be((int)expected,
            "no row may be read twice or skipped across page boundaries");

        // An explicit cap below the row count: the result says rows remain.
        var capped = await executor.ExecuteFetchXmlAllPagesAsync(fetch, maxRecords: PageSize);
        _output.WriteLine($"ExecuteFetchXmlAllPagesAsync (cap {PageSize}): {capped.Count} rows, MoreRecords={capped.MoreRecords}");

        capped.Count.Should().Be(PageSize);
        capped.MoreRecords.Should().BeTrue();
    }
}
