using System.ServiceModel;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Query;
using PPDS.LiveTests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace PPDS.LiveTests.Query;

/// <summary>
/// Read-only live checks that <see cref="QueryExecutor.ExecuteFetchXmlAllPagesAsync(string, int?, System.Threading.CancellationToken)"/>
/// reads every row of a table larger than one 5,000-row page, and says when a cap stopped it (#1736).
/// They create, update and delete nothing.
/// </summary>
/// <remarks>
/// The table is <c>PPDS_TEST_LARGE_TABLE</c> (default <c>solutioncomponent</c>). Its primary key must be named
/// <c>&lt;table&gt;id</c>. The reference count is a FetchXML aggregate, so a table with more than 50,000 rows
/// (the Dataverse aggregate limit) or with 5,000 rows or fewer skips the tests that need it, with the reason.
/// </remarks>
[Trait("Category", "Integration")]
public class QueryExecutorAllPagesLiveTests : LiveTestBase
{
    private const int PageSize = 5000;
    private const string NoCredentials =
        "Client secret credentials not configured. Set DATAVERSE_URL, PPDS_TEST_APP_ID, PPDS_TEST_CLIENT_SECRET, and PPDS_TEST_TENANT_ID.";

    private readonly ITestOutputHelper _output;

    public QueryExecutorAllPagesLiveTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string LargeTable =>
        Environment.GetEnvironmentVariable("PPDS_TEST_LARGE_TABLE")?.Trim() is { Length: > 0 } table
            ? table
            : "solutioncomponent";

    private static string IdFetch(string table, string fetchAttributes = "") =>
        $"<fetch{fetchAttributes}><entity name='{table}'><attribute name='{table}id' /></entity></fetch>";

    [SkippableFact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReturnsEveryRow_OfATableLargerThanOnePage()
    {
        Skip.IfNot(Configuration.HasClientSecretCredentials, NoCredentials);
        var table = LargeTable;
        var expected = await CountWithAggregateAsync(table);

        using var source = await LiveTestHelpers.CreateConnectionSourceAsync(Configuration, "AllPagesLive");
        using var pool = LiveTestHelpers.CreateConnectionPool(new[] { source });
        var executor = new QueryExecutor(pool);
        var fetch = IdFetch(table);

        // Default: no cap, every page.
        var all = await executor.ExecuteFetchXmlAllPagesAsync(fetch);
        _output.WriteLine($"no cap: {all.Count} rows, MoreRecords={all.MoreRecords}, last page {all.PageNumber}");

        all.Count.Should().Be(expected);
        all.MoreRecords.Should().BeFalse();
        all.PageNumber.Should().Be((expected + PageSize - 1) / PageSize);
        all.Records.Select(r => r[$"{table}id"].Value).Distinct().Count().Should().Be(expected,
            "no row may be read twice or skipped across page boundaries");

        // A cap on a page boundary: rows remain, and the cookie continues the read.
        var capped = await executor.ExecuteFetchXmlAllPagesAsync(fetch, maxRecords: PageSize);
        var cappedHasCookie = capped.PagingCookie != null;
        _output.WriteLine($"cap {PageSize}: {capped.Count} rows, MoreRecords={capped.MoreRecords}, cookie present={cappedHasCookie}");

        capped.Count.Should().Be(PageSize);
        capped.MoreRecords.Should().BeTrue();
        cappedHasCookie.Should().BeTrue();

        // A cap inside a page: rows remain and there is no cookie to continue from.
        var small = await executor.ExecuteFetchXmlAllPagesAsync(fetch, maxRecords: 100);
        var smallHasCookie = small.PagingCookie != null;
        _output.WriteLine($"cap 100: {small.Count} rows, MoreRecords={small.MoreRecords}, cookie present={smallHasCookie}");

        small.Count.Should().Be(100);
        small.MoreRecords.Should().BeTrue();
        smallHasCookie.Should().BeFalse();

        // The options overload, on every page request.
        var bypass = await executor.ExecuteFetchXmlAllPagesAsync(
            fetch, maxRecords: null, new QueryExecutionOptions { BypassPlugins = true });
        _output.WriteLine($"options overload (BypassPlugins): {bypass.Count} rows, MoreRecords={bypass.MoreRecords}");

        bypass.Count.Should().Be(expected);
        bypass.MoreRecords.Should().BeFalse();
    }

    [SkippableFact]
    public async Task ExecuteFetchXmlAllPagesAsync_SendsATopQueryOnce_AndReturnsTopRows()
    {
        Skip.IfNot(Configuration.HasClientSecretCredentials, NoCredentials);
        using var source = await LiveTestHelpers.CreateConnectionSourceAsync(Configuration, "AllPagesTopLive");
        using var pool = LiveTestHelpers.CreateConnectionPool(new[] { source });
        var executor = new QueryExecutor(pool);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(IdFetch(LargeTable, " top='10'"));
        _output.WriteLine($"top 10: {result.Count} rows, MoreRecords={result.MoreRecords}, sent {result.ExecutedFetchXml}");

        result.Count.Should().Be(10);
        result.MoreRecords.Should().BeFalse();
        result.ExecutedFetchXml.Should().Contain("top=\"10\"").And.NotContain("page=");
    }

    [SkippableFact]
    public async Task ExecuteFetchXmlAllPagesAsync_TopAbove5000_ReturnsTopRows_AndIsComplete()
    {
        // Sent once, the server answers a top above 5,000 with one page of 5,000 and MoreRecords true
        // (observed live). The method reads it in pages and trims to top.
        Skip.IfNot(Configuration.HasClientSecretCredentials, NoCredentials);
        var table = LargeTable;
        var rows = await CountWithAggregateAsync(table);
        using var source = await LiveTestHelpers.CreateConnectionSourceAsync(Configuration, "AllPagesTop8000Live");
        using var pool = LiveTestHelpers.CreateConnectionPool(new[] { source });
        var executor = new QueryExecutor(pool);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(IdFetch(table, " top='8000'"));
        _output.WriteLine($"top 8000: {result.Count} rows, MoreRecords={result.MoreRecords}, last page {result.PageNumber}");

        result.Count.Should().Be(Math.Min(8000, rows));
        result.MoreRecords.Should().BeFalse();
        result.PagingCookie.Should().BeNull();
        result.Records.Select(r => r[$"{table}id"].Value).Distinct().Count().Should().Be(result.Count);
    }

    /// <summary>
    /// Counts the table with a FetchXML aggregate sent straight through the SDK client: none of PPDS's
    /// paging code is involved. Skips when the table is outside 5,001 to 50,000 rows.
    /// </summary>
    private async Task<int> CountWithAggregateAsync(string table)
    {
        using var client = await LiveTestHelpers.CreateServiceClientAsync(Configuration);
        var countFetch =
            $"<fetch aggregate='true'><entity name='{table}'>" +
            $"<attribute name='{table}id' alias='rowcount' aggregate='count' />" +
            "</entity></fetch>";

        EntityCollection response;
        try
        {
            response = await client.RetrieveMultipleAsync(new FetchExpression(countFetch));
        }
        catch (Exception ex) when (IsAggregateLimitExceeded(ex))
        {
            Skip.If(true, $"{table} has more than 50,000 rows, so the aggregate reference count is refused; set PPDS_TEST_LARGE_TABLE to a table with 5,001 to 50,000 rows.");
            throw;
        }

        var count = Convert.ToInt32(((AliasedValue)response.Entities[0]["rowcount"]).Value);
        _output.WriteLine($"{table}: aggregate count {count}");
        Skip.If(count <= PageSize,
            $"{table} has {count} rows; this scenario needs more than {PageSize}. Set PPDS_TEST_LARGE_TABLE to a table with 5,001 to 50,000 rows.");
        return count;
    }

    /// <summary>
    /// The Dataverse fault code for an aggregate over more than 50,000 rows (observed live, with the message
    /// "The maximum record limit of 50000 is exceeded. Reduce the number of aggregated or grouped records.").
    /// </summary>
    internal const int AggregateLimitErrorCode = unchecked((int)0x8004E023);

    /// <summary>
    /// Whether <paramref name="ex"/> or an inner exception is the Dataverse refusal of an aggregate over
    /// more than 50,000 rows: by fault code or HRESULT first, then by the known message texts.
    /// </summary>
    internal static bool IsAggregateLimitExceeded(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is FaultException<OrganizationServiceFault> fault && fault.Detail?.ErrorCode == AggregateLimitErrorCode)
            {
                return true;
            }

            if (current.HResult == AggregateLimitErrorCode)
            {
                return true;
            }

            if (current.Message.Contains("AggregateQueryRecordLimit", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("aggregate operation exceeded", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("maximum record limit of 50000 is exceeded", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
