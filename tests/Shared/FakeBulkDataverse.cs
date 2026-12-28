using System.Collections.Concurrent;
using System.Globalization;
using System.ServiceModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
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
/// non-retryable fault that names no record, as on a standard table, unless <see cref="PerRecordFaults"/> is set: then the fault carries
/// <c>Plugin.BulkApiErrorDetails</c> naming only the failing records, as on an elastic table. Standard deletes and
/// single creates, updates and upserts answer per request inside ExecuteMultiple, and with ContinueOnError off stop at the first fault, leaving the requests
/// after it without a response; elastic deletes use the same error details. A cancelled token stops a request.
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
        Pool.AnswerTableTypes();
        Pool
            .Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((DataverseClientOptions? _, string? _, CancellationToken ct) =>
            {
                // A real pool does not hand out a client once the caller has cancelled.
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(CreateClient());
            });
        var coordinator = new BatchParallelismCoordinator(Pool.Object);
        Pool.Setup(p => p.BatchCoordinator).Returns(coordinator);
    }

    /// <summary>The mocked pool. Tests may add setups for requests other than bulk writes.</summary>
    public Mock<IDataverseConnectionPool> Pool { get; }

    /// <summary>Values of the <c>name</c> attribute whose records the fake fails.</summary>
    public HashSet<string> FailingNames { get; } = new(StringComparer.Ordinal);

    /// <summary>The text with which the records of <see cref="FailingNames"/> are refused; null for the fake's own.</summary>
    public string? RefusalText { get; set; }

    /// <summary>When set, the table has no CreateMultiple, UpdateMultiple and UpsertMultiple: they are refused with this text.</summary>
    public string? NoBulkMessageText { get; set; }

    /// <summary>Record ids whose deletes the fake fails.</summary>
    public HashSet<Guid> FailingIds { get; } = new();

    /// <summary>When set, entity writes fail per record (elastic table) rather than per request.</summary>
    public bool PerRecordFaults { get; set; }

    /// <summary>
    /// Runs before each request is answered, with a global attempt number; may delay or throw
    /// (for example a transient exception the executor retries).
    /// </summary>
    public Func<OrganizationRequest, int, Task>? BeforeAnswer { get; set; }

    /// <summary>
    /// For a run of two batches at a time: answers the first write request, and cancels when the next two are under way,
    /// which then get no answer. The third can only start once the first batch was counted.
    /// </summary>
    public void CancelWithTwoBatchesUnderWay(CancellationTokenSource caller)
    {
        var writes = 0;
        BeforeAnswer = async (request, _) =>
        {
            if (request is not (CreateMultipleRequest or UpdateMultipleRequest or UpsertMultipleRequest or ExecuteMultipleRequest)) return;
            switch (Interlocked.Increment(ref writes))
            {
                case 1: return;
                case 3: await caller.CancelAsync(); break;
            }
            await Task.Delay(TimeSpan.FromSeconds(20), caller.Token);
        };
    }

    /// <summary>A request whose token is cancelled during <see cref="BeforeAnswer"/> ends without an answer and is not applied.</summary>
    public bool BreaksOffOnCancel { get; set; }

    /// <summary>Runs after a request was applied and before its answer arrives; may throw, so that the answer is lost.</summary>
    public Action<OrganizationRequest>? BeforeReply { get; set; }

    /// <summary>Simulates client release after its last request, including one that failed.</summary>
    public Func<OrganizationRequest?, ValueTask>? OnClientRelease { get; set; }

    /// <summary>The kind of table a metadata read reports: Standard, Elastic or Virtual. Null fails the read, so
    /// the executor does not send the records of a refused batch again and the whole batch fails.</summary>
    public string? TableType { get; set; } = "Standard";

    /// <summary>The fault of a single create, update or upsert inside ExecuteMultiple, besides <see cref="FailingNames"/>.</summary>
    public Func<Entity, OrganizationServiceFault?>? SingleWriteFault { get; set; }

    /// <summary>
    /// Fails an ExecuteMultiple as a whole after a part of it was applied: called after each request inside it with the
    /// number run so far; what it returns is thrown.
    /// </summary>
    public Func<int, Exception?>? FaultInsideExecuteMultiple { get; set; }

    /// <summary>The <c>name</c> of every record the fake has written, once for each time it was written.</summary>
    public ConcurrentQueue<string> WrittenNames { get; } = new();

    /// <summary>Answers requests that are not bulk writes (for example metadata reads); null rejects them.</summary>
    public Func<OrganizationRequest, OrganizationResponse>? OtherRequests { get; set; }

    /// <summary>Answers <see cref="IPooledClient.RetrieveMultipleAsync"/>; null leaves it unanswered.</summary>
    public Func<Microsoft.Xrm.Sdk.Query.QueryBase, EntityCollection>? RetrieveMultiple { get; set; }

    /// <summary>Every request received, in arrival order.</summary>
    public ConcurrentQueue<OrganizationRequest> Requests { get; } = new();

    /// <summary><see cref="Requests"/> without the reads of a table's type.</summary>
    public IEnumerable<OrganizationRequest> Writes => Requests.Where(request => request is not RetrieveEntityRequest);

    /// <summary>The ids whose standard deletes (inside ExecuteMultiple) the fake ran and answered as succeeded.</summary>
    public ConcurrentQueue<Guid> DeletedIds { get; } = new();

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

    private IPooledClient CreateClient()
    {
        OrganizationRequest? lastRequest = null;
        var client = new Mock<IPooledClient>();
        client.SetupGet(c => c.ConnectionName).Returns("fake");
        client.SetupGet(c => c.DisplayName).Returns("fake@test");
        client.SetupGet(c => c.ConnectionId).Returns(Guid.NewGuid());
        client.SetupGet(c => c.RecommendedDegreesOfParallelism).Returns(4);
        client
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
            .Returns((OrganizationRequest request, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                lastRequest = request;
                return AsPooledClientAsync(request, ct);
            });
        client
            .Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>()))
            .Returns((OrganizationRequest request) =>
            {
                lastRequest = request;
                return AsPooledClientAsync(request);
            });
        if (RetrieveMultiple != null)
        {
            client
                .Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Microsoft.Xrm.Sdk.Query.QueryBase query, CancellationToken _) => RetrieveMultiple(query));
        }
        client.Setup(c => c.DisposeAsync()).Returns(() => OnClientRelease?.Invoke(lastRequest) ?? ValueTask.CompletedTask);
        return client.Object;
    }

    /// <summary>As the real pooled client does, hands a sign-in failure on as a <see cref="DataverseAuthenticationException"/>.</summary>
    private async Task<OrganizationResponse> AsPooledClientAsync(OrganizationRequest request, CancellationToken ct = default)
    {
        try
        {
            var answer = await AnswerAsync(request, ct);
            BeforeReply?.Invoke(request);
            return answer;
        }
        catch (Exception ex) when (AuthenticationErrorDetector.IsAuthenticationFailure(ex))
        {
            throw DataverseAuthenticationException.FromException(ex, "fake");
        }
    }

    private async Task<OrganizationResponse> AnswerAsync(OrganizationRequest request, CancellationToken ct)
    {
        Requests.Enqueue(request);

        if (BeforeAnswer != null)
        {
            await BeforeAnswer(request, Interlocked.Increment(ref _attempt));
            if (BreaksOffOnCancel) ct.ThrowIfCancellationRequested();
        }

        switch (request)
        {
            case CreateMultipleRequest create:
                ThrowForFailingTargets(create.Targets);
                RecordWritten(create.Targets.Entities);
                return new CreateMultipleResponse
                {
                    Results = { { "Ids", create.Targets.Entities.Select(_ => Guid.NewGuid()).ToArray() } }
                };

            case UpdateMultipleRequest update:
                ThrowForFailingTargets(update.Targets);
                RecordWritten(update.Targets.Entities);
                return new UpdateMultipleResponse();

            case UpsertMultipleRequest upsert:
                ThrowForFailingTargets(upsert.Targets);
                RecordWritten(upsert.Targets.Entities);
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
                // As Dataverse does: with ContinueOnError off the batch stops at its first fault, and the requests
                // after it are not run and get no response item at all.
                var stopAtFirstFault = executeMultiple.Settings is { ContinueOnError: false };
                var items = new ExecuteMultipleResponseItemCollection();
                for (var i = 0; i < executeMultiple.Requests.Count; i++)
                {
                    if (i > 0 && FaultInsideExecuteMultiple?.Invoke(i) is { } fault) throw fault;

                    if (executeMultiple.Requests[i] is not DeleteRequest)
                    {
                        items.Add(AnswerSingleWrite(executeMultiple.Requests[i], i));
                        if (items[^1].Fault != null && stopAtFirstFault) break;
                        continue;
                    }

                    var target = ((DeleteRequest)executeMultiple.Requests[i]).Target;
                    var faulted = FailingIds.Contains(target.Id);
                    items.Add(new ExecuteMultipleResponseItem
                    {
                        RequestIndex = i,
                        Fault = faulted
                            ? new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = "Simulated delete failure" }
                            : null
                    });

                    if (!faulted)
                    {
                        DeletedIds.Enqueue(target.Id);
                    }
                    else if (stopAtFirstFault)
                    {
                        break;
                    }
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

                if (request is RetrieveEntityRequest { EntityFilters: EntityFilters.Entity } read && TableType != null)
                {
                    var table = new EntityMetadata { LogicalName = read.LogicalName, TableType = TableType };
                    return new RetrieveEntityResponse { Results = { { "EntityMetadata", table } } };
                }

                throw new InvalidOperationException($"FakeBulkDataverse does not answer {request.RequestName}.");
        }
    }

    private void RecordWritten(IEnumerable<Entity> records)
    {
        foreach (var record in records)
        {
            WrittenNames.Enqueue(record.GetAttributeValue<string>("name") ?? string.Empty);
        }
    }

    private ExecuteMultipleResponseItem AnswerSingleWrite(OrganizationRequest request, int index)
    {
        var target = (Entity)request.Parameters["Target"];
        if (SingleWriteFault?.Invoke(target) is { } given)
        {
            return new ExecuteMultipleResponseItem { RequestIndex = index, Fault = given };
        }

        if (target.GetAttributeValue<string>("name") is { } name && FailingNames.Contains(name))
        {
            return new ExecuteMultipleResponseItem
            {
                RequestIndex = index,
                Fault = new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = RefusalText ?? $"Simulated failure of {name}" }
            };
        }

        RecordWritten([target]);
        OrganizationResponse response = request switch
        {
            CreateRequest => new CreateResponse { Results = { { "id", Guid.NewGuid() } } },
            UpdateRequest => new UpdateResponse(),
            UpsertRequest => new UpsertResponse { Results = { { "RecordCreated", true } } },
            _ => throw new InvalidOperationException($"FakeBulkDataverse does not answer {request.RequestName} inside ExecuteMultiple.")
        };
        return new ExecuteMultipleResponseItem { RequestIndex = index, Response = response };
    }

    private void ThrowForFailingTargets(EntityCollection targets)
    {
        if (NoBulkMessageText != null)
        {
            throw new FaultException<OrganizationServiceFault>(
                new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = NoBulkMessageText }, new FaultReason(NoBulkMessageText));
        }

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

        var fault = new OrganizationServiceFault { ErrorCode = NonRetryableErrorCode, Message = RefusalText ?? "Simulated record failure" };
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
