using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using Xunit;

namespace PPDS.Dataverse.Tests.Query;

[Trait("Category", "PlanUnit")]
public class QueryExecutorGetCountTests
{
    /// <summary>
    /// Builds a <see cref="RetrieveTotalRecordCountResponse"/> with the given entity counts.
    /// Uses the SDK <see cref="EntityRecordCountCollection"/> type so the strongly-typed
    /// property accessor works correctly.
    /// </summary>
    private static RetrieveTotalRecordCountResponse BuildCountResponse(
        params (string entity, long count)[] entries)
    {
        var collection = new EntityRecordCountCollection();
        foreach (var (entity, count) in entries)
        {
            collection.Add(entity, count);
        }

        var response = new RetrieveTotalRecordCountResponse();
        response.Results["EntityRecordCountCollection"] = collection;
        return response;
    }

    /// <summary>
    /// Creates a mock pool that returns a mock client. The client's ExecuteAsync
    /// is set up to return the given response for any OrganizationRequest.
    /// </summary>
    private static (Mock<IDataverseConnectionPool> pool, Mock<IPooledClient> client) CreateMockPool(
        OrganizationResponse response)
    {
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        return (mockPool, mockClient);
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_ReturnsCount_WhenEntityFound()
    {
        // Arrange
        var response = BuildCountResponse(("account", 42000L));
        var (mockPool, mockClient) = CreateMockPool(response);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var count = await executor.GetTotalRecordCountAsync("account");

        // Assert
        Assert.Equal(42000L, count);
        mockClient.Verify(
            c => c.ExecuteAsync(
                It.Is<RetrieveTotalRecordCountRequest>(r =>
                    r.EntityNames != null && r.EntityNames.Length == 1 && r.EntityNames[0] == "account"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_ReturnsNull_WhenEntityNotInCollection()
    {
        // Arrange: response has a different entity
        var response = BuildCountResponse(("contact", 100L));
        var (mockPool, _) = CreateMockPool(response);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var count = await executor.GetTotalRecordCountAsync("account");

        // Assert
        Assert.Null(count);
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_DisposesPooledClient()
    {
        // Arrange
        var response = BuildCountResponse(("account", 1L));
        var (mockPool, mockClient) = CreateMockPool(response);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        await executor.GetTotalRecordCountAsync("account");

        // Assert: client was disposed (returned to pool)
        mockClient.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_PassesCancellationToken()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var response = BuildCountResponse(("lead", 500L));
        var (mockPool, mockClient) = CreateMockPool(response);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var count = await executor.GetTotalRecordCountAsync("lead", token);

        // Assert
        Assert.Equal(500L, count);
        mockPool.Verify(
            p => p.GetClientAsync(null, null, token),
            Times.Once);
        mockClient.Verify(
            c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), token),
            Times.Once);
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_ThrowsForNullEntityName()
    {
        // Arrange
        var mockPool = new Mock<IDataverseConnectionPool>();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert: ThrowIfNullOrWhiteSpace throws ArgumentNullException for null
        // (ArgumentNullException derives from ArgumentException)
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => executor.GetTotalRecordCountAsync(null!));
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_ThrowsForEmptyEntityName()
    {
        // Arrange
        var mockPool = new Mock<IDataverseConnectionPool>();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => executor.GetTotalRecordCountAsync(""));
    }

    [Fact]
    public async Task GetTotalRecordCountAsync_ThrowsForWhitespaceEntityName()
    {
        // Arrange
        var mockPool = new Mock<IDataverseConnectionPool>();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => executor.GetTotalRecordCountAsync("   "));
    }
}

[Trait("Category", "PlanUnit")]
public class QueryExecutorGetMinMaxCreatedOnTests
{
    /// <summary>
    /// Creates a mock pool whose client returns the given EntityCollection
    /// from RetrieveMultipleAsync (used by ExecuteFetchXmlAsync).
    /// The implementation now makes two sorted top-1 calls, so the mock
    /// returns the same collection for both.
    /// </summary>
    private static (Mock<IDataverseConnectionPool> pool, Mock<IPooledClient> client) CreateMockPoolForFetchXml(
        EntityCollection entityCollection)
    {
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entityCollection);

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        return (mockPool, mockClient);
    }

    /// <summary>
    /// Builds an EntityCollection that simulates a sorted top-1 response
    /// containing a single record with a createdon attribute.
    /// </summary>
    private static EntityCollection BuildSortedEntityResponse(
        string entityLogicalName,
        DateTime? createdon)
    {
        if (!createdon.HasValue)
        {
            var empty = new EntityCollection();
            empty.EntityName = entityLogicalName;
            return empty;
        }

        var entity = new Entity(entityLogicalName);
        entity["createdon"] = createdon.Value;

        var collection = new EntityCollection(new[] { entity });
        collection.EntityName = entityLogicalName;
        return collection;
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_ReturnsCorrectDates_WhenRecordsExist()
    {
        // Arrange: mock returns a record with createdon for both sorted queries
        var minDate = new DateTime(2020, 1, 15, 8, 30, 0, DateTimeKind.Utc);
        var maxDate = new DateTime(2025, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        var capturedQueries = new System.Collections.Generic.List<string>();
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns<QueryBase, CancellationToken>((q, _) =>
            {
                var fetch = (FetchExpression)q;
                capturedQueries.Add(fetch.Query);
                // Ascending sort = min query, descending = max query
                if (fetch.Query.Contains("descending=\"false\"") || fetch.Query.Contains("descending='false'"))
                    return Task.FromResult(BuildSortedEntityResponse("account", minDate));
                return Task.FromResult(BuildSortedEntityResponse("account", maxDate));
            });

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var (min, max) = await executor.GetMinMaxCreatedOnAsync("account");

        // Assert
        Assert.Equal(minDate, min);
        Assert.Equal(maxDate, max);
        Assert.Equal(2, capturedQueries.Count); // one ascending (min) + one descending (max) query
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_ReturnsNulls_WhenNoRecords()
    {
        // Arrange: empty entity collection (entity has no records)
        var entityCollection = new EntityCollection();
        entityCollection.EntityName = "account";
        var (mockPool, _) = CreateMockPoolForFetchXml(entityCollection);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var (min, max) = await executor.GetMinMaxCreatedOnAsync("account");

        // Assert
        Assert.Null(min);
        Assert.Null(max);
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_ThrowsForNullEntityName()
    {
        // Arrange
        var mockPool = new Mock<IDataverseConnectionPool>();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => executor.GetMinMaxCreatedOnAsync(null!));
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_ThrowsForEmptyEntityName()
    {
        // Arrange
        var mockPool = new Mock<IDataverseConnectionPool>();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => executor.GetMinMaxCreatedOnAsync(""));
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_ThrowsForWhitespaceEntityName()
    {
        // Arrange
        var mockPool = new Mock<IDataverseConnectionPool>();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => executor.GetMinMaxCreatedOnAsync("   "));
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_ExecutesSortedTopOneQueries()
    {
        // Arrange
        var date = new DateTime(2023, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var entityCollection = BuildSortedEntityResponse("contact", date);

        var capturedQueries = new System.Collections.Generic.List<string>();
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback<QueryBase, CancellationToken>((q, _) =>
            {
                if (q is FetchExpression fe) capturedQueries.Add(fe.Query);
            })
            .ReturnsAsync(entityCollection);

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        var executor = new QueryExecutor(mockPool.Object);

        // Act
        await executor.GetMinMaxCreatedOnAsync("contact");

        // Assert: two sorted top-1 queries, no aggregate
        Assert.Equal(2, capturedQueries.Count);

        // Both queries should use top="1", sorted by createdon, no aggregate
        foreach (var query in capturedQueries)
        {
            Assert.Contains("top=\"1\"", query);
            Assert.Contains("name=\"contact\"", query);
            Assert.Contains("name=\"createdon\"", query);
            Assert.DoesNotContain("aggregate", query);
        }

        // One ascending, one descending
        Assert.Contains(capturedQueries, q => q.Contains("descending=\"false\""));
        Assert.Contains(capturedQueries, q => q.Contains("descending=\"true\""));
    }

    [Fact]
    public async Task GetMinMaxCreatedOnAsync_DisposesPooledClients()
    {
        // Arrange
        var entityCollection = BuildSortedEntityResponse(
            "account",
            new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var (mockPool, mockClient) = CreateMockPoolForFetchXml(entityCollection);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        await executor.GetMinMaxCreatedOnAsync("account");

        // Assert: client was disposed twice (once per sorted query via ExecuteFetchXmlAsync)
        mockClient.Verify(c => c.DisposeAsync(), Times.Exactly(2));
    }
}

// ═══════════════════════════════════════════════════════════════
//  AC-06 / AC-07: Bypass hints set OrganizationRequest parameters
// ═══════════════════════════════════════════════════════════════

[Trait("Category", "PlanUnit")]
public class QueryExecutorBypassHintTests
{
    private const string ValidFetchXml =
        "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";

    /// <summary>
    /// Builds a mock pool whose client captures ExecuteAsync request parameters
    /// and returns a valid (empty) RetrieveMultipleResponse.
    /// </summary>
    private static (Mock<IDataverseConnectionPool> pool, Mock<IPooledClient> client)
        CreateMockPoolCapturingExecuteAsync(
            out List<OrganizationRequest> capturedRequests)
    {
        var requests = new List<OrganizationRequest>();
        capturedRequests = requests;

        var entityCollection = new EntityCollection();
        entityCollection.EntityName = "account";

        var response = new RetrieveMultipleResponse();
        response.Results["EntityCollection"] = entityCollection;

        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrganizationRequest, CancellationToken>((req, _) => requests.Add(req))
            .ReturnsAsync(response);

        // Also mock RetrieveMultipleAsync for the non-options path (should not be called here)
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entityCollection);

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        return (mockPool, mockClient);
    }

    // ── AC-06: BYPASS_PLUGINS sets BypassCustomPluginExecution header ─────

    [Fact]
    public async Task ExecuteFetchXmlAsync_BypassPlugins_SetsParameterOnRequest()
    {
        // Arrange
        var (mockPool, _) = CreateMockPoolCapturingExecuteAsync(out var capturedRequests);
        var executor = new QueryExecutor(mockPool.Object);
        var options = new QueryExecutionOptions { BypassPlugins = true };

        // Act
        await executor.ExecuteFetchXmlAsync(
            ValidFetchXml,
            pageNumber: null,
            pagingCookie: null,
            includeCount: false,
            executionOptions: options);

        // Assert: ExecuteAsync was called with the bypass parameter set
        Assert.Single(capturedRequests);
        var req = capturedRequests[0];
        Assert.True(req.Parameters.ContainsKey("BypassCustomPluginExecution"),
            "BypassCustomPluginExecution key must be present in the request parameters");
        Assert.Equal(true, req.Parameters["BypassCustomPluginExecution"]);
    }

    [Fact]
    public async Task ExecuteFetchXmlAsync_BypassPlugins_DoesNotSetFlowsParameter()
    {
        // Arrange: only BYPASS_PLUGINS set — flows parameter must NOT be added
        var (mockPool, _) = CreateMockPoolCapturingExecuteAsync(out var capturedRequests);
        var executor = new QueryExecutor(mockPool.Object);
        var options = new QueryExecutionOptions { BypassPlugins = true, BypassFlows = false };

        // Act
        await executor.ExecuteFetchXmlAsync(
            ValidFetchXml, null, null, false, options);

        // Assert
        Assert.Single(capturedRequests);
        Assert.False(capturedRequests[0].Parameters.ContainsKey("SuppressCallbackRegistrationExpanderJob"),
            "SuppressCallbackRegistrationExpanderJob must not be set when BypassFlows is false");
    }

    // ── AC-07: BYPASS_FLOWS sets SuppressCallbackRegistrationExpanderJob ─

    [Fact]
    public async Task ExecuteFetchXmlAsync_BypassFlows_SetsParameterOnRequest()
    {
        // Arrange
        var (mockPool, _) = CreateMockPoolCapturingExecuteAsync(out var capturedRequests);
        var executor = new QueryExecutor(mockPool.Object);
        var options = new QueryExecutionOptions { BypassFlows = true };

        // Act
        await executor.ExecuteFetchXmlAsync(
            ValidFetchXml, null, null, false, options);

        // Assert
        Assert.Single(capturedRequests);
        var req = capturedRequests[0];
        Assert.True(req.Parameters.ContainsKey("SuppressCallbackRegistrationExpanderJob"),
            "SuppressCallbackRegistrationExpanderJob key must be present in the request parameters");
        Assert.Equal(true, req.Parameters["SuppressCallbackRegistrationExpanderJob"]);
    }

    [Fact]
    public async Task ExecuteFetchXmlAsync_BypassFlows_DoesNotSetPluginsParameter()
    {
        // Arrange: only BYPASS_FLOWS set — plugins parameter must NOT be added
        var (mockPool, _) = CreateMockPoolCapturingExecuteAsync(out var capturedRequests);
        var executor = new QueryExecutor(mockPool.Object);
        var options = new QueryExecutionOptions { BypassPlugins = false, BypassFlows = true };

        // Act
        await executor.ExecuteFetchXmlAsync(
            ValidFetchXml, null, null, false, options);

        // Assert
        Assert.Single(capturedRequests);
        Assert.False(capturedRequests[0].Parameters.ContainsKey("BypassCustomPluginExecution"),
            "BypassCustomPluginExecution must not be set when BypassPlugins is false");
    }

    [Fact]
    public async Task ExecuteFetchXmlAsync_BothBypassFlags_SetsBothParameters()
    {
        // Arrange: both BYPASS_PLUGINS and BYPASS_FLOWS active simultaneously
        var (mockPool, _) = CreateMockPoolCapturingExecuteAsync(out var capturedRequests);
        var executor = new QueryExecutor(mockPool.Object);
        var options = new QueryExecutionOptions { BypassPlugins = true, BypassFlows = true };

        // Act
        await executor.ExecuteFetchXmlAsync(
            ValidFetchXml, null, null, false, options);

        // Assert: both parameters are set
        Assert.Single(capturedRequests);
        var req = capturedRequests[0];
        Assert.Equal(true, req.Parameters["BypassCustomPluginExecution"]);
        Assert.Equal(true, req.Parameters["SuppressCallbackRegistrationExpanderJob"]);
    }

    [Fact]
    public async Task ExecuteFetchXmlAsync_NullOptions_UsesStandardPath()
    {
        // Arrange: when executionOptions is null, falls through to standard RetrieveMultiple path
        var entityCollection = new EntityCollection();
        entityCollection.EntityName = "account";

        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entityCollection);

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        var executor = new QueryExecutor(mockPool.Object);

        // Act: null options — standard path
        await executor.ExecuteFetchXmlAsync(
            ValidFetchXml, null, null, false, executionOptions: null);

        // Assert: standard RetrieveMultipleAsync was used (no ExecuteAsync for bypass)
        mockClient.Verify(
            c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()),
            Times.Once);
        mockClient.Verify(
            c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}

// ═══════════════════════════════════════════════════════════════
//  C2: ExecuteFetchXmlAllPagesAsync respects maxRecords cap
// ═══════════════════════════════════════════════════════════════

[Trait("Category", "PlanUnit")]
public class QueryExecutorAllPagesTests
{
    /// <summary>
    /// Builds an EntityCollection containing <paramref name="count"/> synthetic records
    /// with the given MoreRecords/PagingCookie state.
    /// </summary>
    private static EntityCollection BuildPage(string entity, int count, bool moreRecords, string? pagingCookie)
    {
        var entities = new List<Entity>(count);
        for (var i = 0; i < count; i++)
        {
            var e = new Entity(entity, Guid.NewGuid());
            e["name"] = $"row-{i}";
            entities.Add(e);
        }
        var coll = new EntityCollection(entities)
        {
            EntityName = entity,
            MoreRecords = moreRecords,
            PagingCookie = pagingCookie ?? string.Empty
        };
        return coll;
    }

    /// <summary>
    /// Sets up a mock pool whose client returns the supplied sequence of
    /// EntityCollections on successive RetrieveMultipleAsync calls.
    /// </summary>
    private static (Mock<IDataverseConnectionPool> pool, Mock<IPooledClient> client, Action<int> getCallCount)
        CreateMockPoolWithPages(params EntityCollection[] pages)
    {
        var callCount = 0;
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns<QueryBase, CancellationToken>((_, _) =>
            {
                var page = pages[Math.Min(callCount, pages.Length - 1)];
                callCount++;
                return Task.FromResult(page);
            });

        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);

        Action<int> verifier = expected => Assert.Equal(expected, callCount);
        return (mockPool, mockClient, verifier);
    }

    private const string ValidFetchXml =
        "<fetch><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_TrimsResults_WhenFirstPageExceedsMaxRecords()
    {
        // Arrange: server returns 5000 rows in one page, but caller asked for 100.
        // Prior bug: whole 5000-row page was returned to caller; new behavior trims to 100.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 100);

        // Assert
        Assert.Equal(100, result.Records.Count);
        Assert.Equal(100, result.Count);
        verifyCalls(1); // No second page fetched — we already had enough
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_DoesNotFetchNextPage_WhenCapReached()
    {
        // Arrange: first page has 5000, MoreRecords=true — but maxRecords=5000 reached, so stop.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var page2 = BuildPage("account", count: 5000, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 5000);

        // Assert
        Assert.Equal(5000, result.Records.Count);
        verifyCalls(1); // Second page must NOT have been fetched
        // Rows remain beyond the cap: the result must say so, with the cookie to continue (#1736).
        Assert.True(result.MoreRecords);
        Assert.Equal("cookie-1", result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReadsEveryPage_WhenNoCapGiven()
    {
        // #1736: the default used to stop at 5000 rows and report the result as complete.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var page2 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-2");
        var page3 = BuildPage("account", count: 1, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2, page3);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml);

        Assert.Equal(10_001, result.Records.Count);
        Assert.Equal(10_001, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        verifyCalls(3);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReportsMoreRecords_WithoutCookie_WhenCapTrimsAPage()
    {
        // The first page's cookie points after all 5000 of its rows; continuing from it would skip
        // the 4900 rows dropped to meet the cap, so no cookie is returned.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var (mockPool, _, _) = CreateMockPoolWithPages(page1);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 100);

        Assert.Equal(100, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ContinuingFromTheCookieAtAPageBoundary_LosesAndRepeatsNothing()
    {
        // A fake table of 10 rows served in pages of 3 (the query's own count). The cookie names the
        // last row returned, as Dataverse's does; a request without a cookie pages by number.
        const int total = 10;
        const int size = 3;
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns<QueryBase, CancellationToken>((q, _) =>
            {
                var fetch = System.Xml.Linq.XDocument.Parse(((FetchExpression)q).Query).Root!;
                var cookie = fetch.Attribute("paging-cookie")?.Value;
                var page = int.Parse(fetch.Attribute("page")?.Value ?? "1");
                var start = cookie != null ? int.Parse(cookie.Substring("after-".Length)) + 1 : (page - 1) * size;
                var end = Math.Min(start + size, total);
                var entities = new List<Entity>();
                for (var i = start; i < end; i++)
                {
                    var e = new Entity("account", new Guid(i + 1, 0, 0, new byte[8]));
                    e["name"] = $"row-{i}";
                    entities.Add(e);
                }
                return Task.FromResult(new EntityCollection(entities)
                {
                    EntityName = "account",
                    MoreRecords = end < total,
                    PagingCookie = $"after-{end - 1}"
                });
            });
        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);
        var executor = new QueryExecutor(mockPool.Object);
        const string fetchXml = "<fetch count=\"3\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>";

        var capped = await executor.ExecuteFetchXmlAllPagesAsync(fetchXml, maxRecords: 6);

        Assert.Equal(6, capped.Count);
        Assert.True(capped.MoreRecords);
        Assert.NotNull(capped.PagingCookie);
        Assert.Equal(2, capped.PageNumber);

        var names = new List<object?>();
        names.AddRange(capped.Records.Select(r => r["name"].Value));
        var pageNumber = capped.PageNumber;
        var cookie = capped.PagingCookie;
        var more = true;
        while (more)
        {
            var next = await executor.ExecuteFetchXmlAsync(fetchXml, pageNumber + 1, cookie);
            names.AddRange(next.Records.Select(r => r["name"].Value));
            pageNumber++;
            cookie = next.PagingCookie;
            more = next.MoreRecords;
        }

        Assert.Equal(Enumerable.Range(0, total).Select(i => (object?)$"row-{i}"), names);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_Refuses_APageThatSaysMoreButReturnsNoRows()
    {
        // Without the check, a read with no cap would request such pages for ever.
        var empty = BuildPage("account", count: 0, moreRecords: true, pagingCookie: "cookie-1");
        var last = BuildPage("account", count: 1, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(empty, last);
        var executor = new QueryExecutor(mockPool.Object);

        var ex = await Assert.ThrowsAsync<PPDS.Dataverse.Query.Execution.QueryExecutionException>(
            () => executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml));

        Assert.Equal(PPDS.Dataverse.Query.Execution.QueryErrorCode.ExecutionFailed, ex.ErrorCode);
        verifyCalls(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10_000)]
    public async Task ExecuteFetchXmlAllPagesAsync_Refuses_APageThatRepeatsThePreviousCookie(int? maxRecords)
    {
        // Without the check, a read with no cap would collect the same rows again until memory ran out.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "same");
        var page2 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "same");
        var last = BuildPage("account", count: 1, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2, last);
        var executor = new QueryExecutor(mockPool.Object);

        var ex = await Assert.ThrowsAsync<PPDS.Dataverse.Query.Execution.QueryExecutionException>(
            () => executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords));

        Assert.Equal(PPDS.Dataverse.Query.Execution.QueryErrorCode.ExecutionFailed, ex.ErrorCode);
        verifyCalls(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(8)]
    public async Task ExecuteFetchXmlAllPagesAsync_Refuses_APageThatReturnsAnyEarlierCookie(int? maxRecords)
    {
        // Cookies A, B, A: not the cookie of the page before, but the read would go round in a circle.
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(
            BuildPage("account", count: 2, moreRecords: true, pagingCookie: "A"),
            BuildPage("account", count: 2, moreRecords: true, pagingCookie: "B"),
            BuildPage("account", count: 2, moreRecords: true, pagingCookie: "A"),
            BuildPage("account", count: 2, moreRecords: false, pagingCookie: null));
        var executor = new QueryExecutor(mockPool.Object);

        var ex = await Assert.ThrowsAsync<PPDS.Dataverse.Query.Execution.QueryExecutionException>(
            () => executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords));

        Assert.Equal(PPDS.Dataverse.Query.Execution.QueryErrorCode.ExecutionFailed, ex.ErrorCode);
        verifyCalls(3);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_AllAttributes_ColumnsIncludeAColumnFirstSeenOnALaterPage()
    {
        // Dataverse omits empty values, so page 1 does not show that the table has a telephone1 column.
        var page1 = BuildPage("account", count: 2, moreRecords: true, pagingCookie: "A");
        var page2 = BuildPage("account", count: 2, moreRecords: false, pagingCookie: null);
        page2.Entities[1]["telephone1"] = "555-0100";
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(
            "<fetch><entity name='account'><all-attributes /></entity></fetch>");

        Assert.Equal(4, result.Count);
        Assert.True(result.Records[3].ContainsKey("telephone1"));
        Assert.Single(result.Columns, c => c.LogicalName == "telephone1");
        foreach (var name in result.Records.SelectMany(r => r.Keys).Distinct())
        {
            Assert.Single(result.Columns, c => c.LogicalName == name);
        }
        verifyCalls(2);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_DoesNotSendAPagingCookieLeftInTheQuery()
    {
        var sent = new List<string>();
        var (mockPool, mockClient, _) = CreateMockPoolWithPages();
        var pages = new Queue<EntityCollection>(new[]
        {
            BuildPage("account", count: 2, moreRecords: true, pagingCookie: null),
            BuildPage("account", count: 1, moreRecords: false, pagingCookie: null)
        });
        mockClient.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Callback<QueryBase, CancellationToken>((q, _) => sent.Add(((FetchExpression)q).Query))
            .ReturnsAsync(() => pages.Dequeue());
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(
            "<fetch page='4' paging-cookie='old'><entity name='account'><attribute name='name' /></entity></fetch>");

        Assert.Equal(3, result.Count);
        Assert.Equal(2, sent.Count);
        Assert.All(sent, xml => Assert.DoesNotContain("paging-cookie", xml));
        Assert.Contains("page=\"1\"", sent[0]);
        Assert.Contains("page=\"2\"", sent[1]);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReturnsNullCookie_WhenCapEndsOnPageWithEmptyCookie()
    {
        var page = BuildPage("account", count: 2, moreRecords: true, pagingCookie: string.Empty);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 2);

        Assert.Equal(2, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        Assert.Equal(1, result.PageNumber);
        verifyCalls(1);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReadsEveryPage_WhenPagesCarryNoCookie()
    {
        // Paging by page number alone (no cookie on any page) is progress, not a repeat.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: null);
        var page2 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: null);
        var page3 = BuildPage("account", count: 7, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2, page3);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml);

        Assert.Equal(10_007, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Equal(3, result.PageNumber);
        verifyCalls(3);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReportsMoreRecords_WhenCapTrimsTheLastPage()
    {
        // Dataverse says this is the last page, but rows of it were dropped for the cap.
        var page1 = BuildPage("account", count: 5000, moreRecords: false, pagingCookie: null);
        var (mockPool, _, _) = CreateMockPoolWithPages(page1);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 4000);

        Assert.Equal(4000, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_IsComplete_WhenCapEqualsEveryRow()
    {
        var page1 = BuildPage("account", count: 5000, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 5000);

        Assert.Equal(5000, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
        verifyCalls(1);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ReturnsLastPageAndCookie_SoTheCallerCanContinue()
    {
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var page2 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-2");
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 10_000);

        Assert.Equal(10_000, result.Count);
        Assert.True(result.MoreRecords);
        Assert.Equal("cookie-2", result.PagingCookie);
        Assert.Equal(2, result.PageNumber);
        verifyCalls(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ExecuteFetchXmlAllPagesAsync_RejectsCapBelowOne(int maxRecords)
    {
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(
            BuildPage("account", count: 1, moreRecords: false, pagingCookie: null));
        var executor = new QueryExecutor(mockPool.Object);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: maxRecords));
        verifyCalls(0);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_SendsATopQueryOnceUnpaged()
    {
        // A top query is its own limit. Paging it would rewrite top as the page size and read on past it.
        var sent = new List<string>();
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .Returns<QueryBase, CancellationToken>((q, _) =>
            {
                sent.Add(((FetchExpression)q).Query);
                return Task.FromResult(BuildPage("account", count: 10, moreRecords: true, pagingCookie: "cookie"));
            });
        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);
        var executor = new QueryExecutor(mockPool.Object);

        var result = await executor.ExecuteFetchXmlAllPagesAsync(
            "<fetch top=\"10\"><entity name=\"account\"><attribute name=\"name\" /></entity></fetch>");

        Assert.Single(sent);
        Assert.Contains("top=\"10\"", sent[0]);
        Assert.DoesNotContain("page=", sent[0]);
        Assert.Equal(10, result.Count);
        Assert.False(result.MoreRecords);
        Assert.Null(result.PagingCookie);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_ContinuesPaging_WhenUnderCap()
    {
        // Arrange: first page returns 5000 with MoreRecords=true, second page returns 500 terminal.
        // Caller asks for 5500 rows → both pages fetched, final count == 5500 (not trimmed).
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var page2 = BuildPage("account", count: 500, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 5500);

        // Assert
        Assert.Equal(5500, result.Records.Count);
        verifyCalls(2);
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_TrimsResults_WhenSecondPageOvershoots()
    {
        // Arrange: caller asks for 5500, first page returns 5000, second returns 5000.
        // Combined total 10000 is trimmed to 5500.
        var page1 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-1");
        var page2 = BuildPage("account", count: 5000, moreRecords: true, pagingCookie: "cookie-2");
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1, page2);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 5500);

        // Assert
        Assert.Equal(5500, result.Records.Count);
        // Two pages fetched (first did not satisfy cap on its own), but no third page fetched
        verifyCalls(2);
        Assert.True(result.MoreRecords);
        Assert.Null(result.PagingCookie); // rows of page 2 were dropped; its cookie would skip them
    }

    [Fact]
    public async Task ExecuteFetchXmlAllPagesAsync_TerminatesOnMoreRecordsFalse_WhenUnderCap()
    {
        // Arrange: single terminal page with only 50 rows; maxRecords far above.
        var page1 = BuildPage("account", count: 50, moreRecords: false, pagingCookie: null);
        var (mockPool, _, verifyCalls) = CreateMockPoolWithPages(page1);
        var executor = new QueryExecutor(mockPool.Object);

        // Act
        var result = await executor.ExecuteFetchXmlAllPagesAsync(ValidFetchXml, maxRecords: 10_000);

        // Assert
        Assert.Equal(50, result.Records.Count);
        Assert.False(result.MoreRecords);
        verifyCalls(1);
    }
}

// ═══════════════════════════════════════════════════════════════
//  C4: GetMinMaxCreatedOnAsync validates entity logical name
// ═══════════════════════════════════════════════════════════════

[Trait("Category", "PlanUnit")]
public class QueryExecutorEntityNameValidationTests
{
    private static (Mock<IDataverseConnectionPool> pool, Mock<IPooledClient> client) CreateSafeMockPool()
    {
        var empty = new EntityCollection { EntityName = "account" };
        var mockClient = new Mock<IPooledClient>();
        mockClient
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(empty);
        var mockPool = new Mock<IDataverseConnectionPool>();
        mockPool
            .Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockClient.Object);
        return (mockPool, mockClient);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("contact")]
    [InlineData("new_myentity")]
    [InlineData("prefix_entity_01")]
    public async Task GetMinMaxCreatedOnAsync_AcceptsValidLogicalNames(string entityLogicalName)
    {
        // Arrange
        var (mockPool, _) = CreateSafeMockPool();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert: does not throw for well-formed lowercase logical names
        var (min, max) = await executor.GetMinMaxCreatedOnAsync(entityLogicalName);
        Assert.Null(min);
        Assert.Null(max);
    }

    [Theory]
    [InlineData("Account")]               // uppercase letter
    [InlineData("1account")]              // starts with digit
    [InlineData("account'; drop table")] // injection attempt with quote + spaces
    [InlineData("acc<evil/>")]            // angle brackets / XML-ish injection
    [InlineData("acc&amp;")]              // ampersand
    [InlineData("acc\"quoted\"")]         // embedded quotes
    [InlineData("acc-dash")]              // dash not allowed
    [InlineData("acc.dot")]               // dot not allowed
    public async Task GetMinMaxCreatedOnAsync_RejectsInvalidOrUnsafeLogicalNames(string entityLogicalName)
    {
        // Arrange
        var (mockPool, mockClient) = CreateSafeMockPool();
        var executor = new QueryExecutor(mockPool.Object);

        // Act & Assert: regex backstop throws before any query is issued
        await Assert.ThrowsAsync<ArgumentException>(
            () => executor.GetMinMaxCreatedOnAsync(entityLogicalName));

        mockClient.Verify(
            c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
