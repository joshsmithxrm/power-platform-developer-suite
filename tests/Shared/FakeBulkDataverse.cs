using System.Collections.Concurrent;
using System.Globalization;
using System.ServiceModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Moq;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;

namespace PPDS.Tests.Shared;

/// <summary>
/// In-process stand-in for Dataverse behind the real <see cref="BulkOperationExecutor"/>: a mocked connection
/// pool whose clients answer the bulk requests the executor sends, failing the records named in
/// <see cref="FailingNames"/> (entity writes, by their <c>name</c> attribute) or <see cref="FailingIds"/> (deletes).
/// Every request is recorded so a test can compare what was sent.
/// </summary>
/// <remarks>
/// For CreateMultiple, UpdateMultiple and UpsertMultiple a failing record fails its whole request with a
/// non-retryable fault, as on a standard table, unless <see cref="PerRecordFaults"/> is set: then the fault carries
/// <c>Plugin.BulkApiErrorDetails</c> naming only the failing records, as on an elastic table. Standard deletes
/// answer per request inside ExecuteMultiple; elastic deletes use the same error details.
/// </remarks>
internal sealed class FakeBulkDataverse
{
    private const int NonRetryableErrorCode = -2147220891;
    private int _attempt;

    public FakeBulkDataverse(int parallelism = 1)
    {
        Pool = new Mock<IDataverseConnectionPool>();
        Pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(parallelism);
        Pool.Setup(p => p.Statistics).Returns(new PoolStatistics());
        Pool
            .Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => CreateClient());
        var coordinator = new BatchParallelismCoordinator(Pool.Object);
        Pool.Setup(p => p.BatchCoordinator).Returns(coordinator);
    }

    /// <summary>The mocked pool. Tests may add setups for requests other than bulk writes.</summary>
    public Mock<IDataverseConnectionPool> Pool { get; }

    /// <summary>Values of the <c>name</c> attribute whose records the fake fails.</summary>
    public HashSet<string> FailingNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Record ids whose deletes the fake fails.</summary>
    public HashSet<Guid> FailingIds { get; } = new();

    /// <summary>When set, entity writes fail per record (elastic table) rather than per request.</summary>
    public bool PerRecordFaults { get; set; }

    /// <summary>
    /// Runs before each request is answered, with a global attempt number; may delay or throw
    /// (for example a transient exception the executor retries).
    /// </summary>
    public Func<OrganizationRequest, int, Task>? BeforeAnswer { get; set; }

    /// <summary>Answers requests that are not bulk writes (for example metadata reads); null rejects them.</summary>
    public Func<OrganizationRequest, OrganizationResponse>? OtherRequests { get; set; }

    /// <summary>Every request received, in arrival order.</summary>
    public ConcurrentQueue<OrganizationRequest> Requests { get; } = new();

    /// <summary>Builds the real executor over this fake.</summary>
    public BulkOperationExecutor CreateExecutor(int maxParallelBatches = 1, int maxConnectionRetries = 3)
    {
        var options = new DataverseOptions
        {
            BulkOperations = new BulkOperationOptions { BatchSize = 100, MaxParallelBatches = maxParallelBatches },
            Pool = new ConnectionPoolOptions { MaxConnectionRetries = maxConnectionRetries }
        };

        var throttle = new Mock<IThrottleTracker>();
        throttle.Setup(t => t.IsThrottled(It.IsAny<string>())).Returns(false);

        return new BulkOperationExecutor(
            Pool.Object,
            throttle.Object,
            Options.Create(options),
            NullLogger<BulkOperationExecutor>.Instance);
    }

    /// <summary>The bulk write requests received (not metadata reads), each described by <see cref="Describe"/>.</summary>
    public List<string> DescribeWriteRequests() =>
        Requests
            .Where(r => r is CreateMultipleRequest or UpdateMultipleRequest or UpsertMultipleRequest or ExecuteMultipleRequest
                        || r.RequestName == "DeleteMultiple")
            .Select(Describe)
            .ToList();

    /// <summary>
    /// A complete text description of a request: its type and message name, then every parameter in key order,
    /// with entity collections, references and nested requests spelled out. Two requests with the same
    /// description carry the same content.
    /// </summary>
    public static string Describe(OrganizationRequest request)
    {
        var sb = new StringBuilder();
        sb.Append(request.GetType().Name).Append(':').Append(request.RequestName);
        foreach (var key in request.Parameters.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            sb.Append('|').Append(key).Append('=').Append(DescribeValue(request.Parameters[key]));
        }

        return sb.ToString();
    }

    private static string DescribeValue(object? value) => value switch
    {
        null => "null",
        EntityCollection ec => $"{ec.EntityName}[{string.Join(",", ec.Entities.Select(DescribeEntity))}]",
        EntityReferenceCollection refs => $"[{string.Join(",", refs.Select(r => $"{r.LogicalName}:{r.Id}"))}]",
        EntityReference er => $"{er.LogicalName}:{er.Id}",
        OrganizationRequestCollection requests => $"[{string.Join(",", requests.Select(Describe))}]",
        ExecuteMultipleSettings s => $"ContinueOnError:{s.ContinueOnError};ReturnResponses:{s.ReturnResponses}",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static string DescribeEntity(Entity e)
    {
        var attributes = e.Attributes
            .OrderBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => $"{a.Key}={DescribeValue(a.Value)}");
        var keys = e.KeyAttributes
            .OrderBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => $"{a.Key}={DescribeValue(a.Value)}");
        return $"{e.LogicalName}({e.Id};{string.Join(";", attributes)};keys:{string.Join(";", keys)})";
    }

    /// <summary>Optional release failure after the last request on this client.</summary>
    public Func<OrganizationRequest?, ValueTask>? OnClientRelease { get; set; }

    private IPooledClient CreateClient()
    {
        OrganizationRequest? last = null;
        var client = new Mock<IPooledClient>();
        client.SetupGet(c => c.ConnectionName).Returns("fake");
        client.SetupGet(c => c.DisplayName).Returns("fake@test");
        client.SetupGet(c => c.ConnectionId).Returns(Guid.NewGuid());
        client.SetupGet(c => c.RecommendedDegreesOfParallelism).Returns(4);
        client
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((OrganizationRequest request, CancellationToken _) =>
            {
                last = request;
                return AnswerAsync(request);
            });
        client.Setup(c => c.DisposeAsync()).Returns(() => OnClientRelease?.Invoke(last) ?? ValueTask.CompletedTask);
        return client.Object;
    }

    private async Task<OrganizationResponse> AnswerAsync(OrganizationRequest request)
    {
        Requests.Enqueue(request);

        if (BeforeAnswer != null)
        {
            await BeforeAnswer(request, Interlocked.Increment(ref _attempt));
        }

        switch (request)
        {
            case CreateMultipleRequest create:
                ThrowForFailingTargets(create.Targets);
                return new CreateMultipleResponse
                {
                    Results = { { "Ids", create.Targets.Entities.Select(_ => Guid.NewGuid()).ToArray() } }
                };

            case UpdateMultipleRequest update:
                ThrowForFailingTargets(update.Targets);
                return new UpdateMultipleResponse();

            case UpsertMultipleRequest upsert:
                ThrowForFailingTargets(upsert.Targets);
                var upsertResponse = new UpsertMultipleResponse();
                upsertResponse["Results"] = upsert.Targets.Entities
                    .Select(_ =>
                    {
                        var item = new UpsertResponse();
                        item["RecordCreated"] = true;
                        return item;
                    })
                    .ToArray();
                return upsertResponse;

            case ExecuteMultipleRequest executeMultiple:
                var items = new ExecuteMultipleResponseItemCollection();
                for (var i = 0; i < executeMultiple.Requests.Count; i++)
                {
                    var target = ((DeleteRequest)executeMultiple.Requests[i]).Target;
                    items.Add(new ExecuteMultipleResponseItem
                    {
                        RequestIndex = i,
                        Fault = FailingIds.Contains(target.Id)
                            ? new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = "Simulated delete failure" }
                            : null
                    });
                }

                var executeResponse = new ExecuteMultipleResponse();
                executeResponse["Responses"] = items;
                executeResponse["IsFaulted"] = items.Any(item => item.Fault != null);
                return executeResponse;

            default:
                if (request.RequestName == "DeleteMultiple")
                {
                    var targets = (EntityReferenceCollection)request.Parameters["Targets"];
                    var failing = targets
                        .Select((r, i) => (r, i))
                        .Where(x => FailingIds.Contains(x.r.Id))
                        .Select(x => x.i)
                        .ToList();
                    if (failing.Count > 0)
                    {
                        throw PerRecordFault(failing);
                    }

                    return new OrganizationResponse();
                }

                if (OtherRequests != null)
                {
                    return OtherRequests(request);
                }

                throw new InvalidOperationException($"FakeBulkDataverse does not answer {request.RequestName}.");
        }
    }

    private void ThrowForFailingTargets(EntityCollection targets)
    {
        var failing = targets.Entities
            .Select((e, i) => (e, i))
            .Where(x => x.e.GetAttributeValue<string>("name") is { } name && FailingNames.Contains(name))
            .Select(x => x.i)
            .ToList();

        if (failing.Count == 0)
        {
            return;
        }

        if (PerRecordFaults)
        {
            throw PerRecordFault(failing);
        }

        var fault = new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = "Simulated record failure" };
        throw new FaultException<OrganizationServiceFault>(fault, new FaultReason(fault.Message));
    }

    private static FaultException<OrganizationServiceFault> PerRecordFault(IEnumerable<int> requestIndexes)
    {
        var fault = new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = "Simulated partial failure" };
        fault.ErrorDetails["Plugin.BulkApiErrorDetails"] = JsonSerializer.Serialize(
            requestIndexes.Select(i => new { RequestIndex = i, StatusCode = 400 }).ToList());
        return new FaultException<OrganizationServiceFault>(fault, new FaultReason(fault.Message));
    }
}
