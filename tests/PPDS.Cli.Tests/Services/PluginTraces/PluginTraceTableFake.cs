using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Tests.Services.PluginTraces;

/// <summary>One row of the faked plug-in trace table.</summary>
internal sealed record FakeTraceRow(
    string TypeName,
    DateTime CreatedOnUtc,
    string? MessageName = null,
    string? PrimaryEntity = null,
    int Mode = 0,
    int? DurationMs = null,
    string? ExceptionDetails = null,
    Guid? CorrelationId = null,
    Guid? StepId = null)
{
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>
/// A recording fake of the plug-in trace table behind a pooled client: no network. It evaluates the
/// list query's conditions (and refuses any it does not know, so a test cannot pass by accident),
/// removes a row on a per-record delete, and records every pooled client taken and every client call
/// that is neither a read nor a per-record delete (a bulk delete or an Execute would show there).
/// </summary>
internal sealed class PluginTraceTableFake
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, FakeTraceRow> _rows;
    private readonly Mock<IPooledClient> _client = new(MockBehavior.Loose);

    /// <summary>The steps that exist, by ID, with their stage.</summary>
    public Dictionary<Guid, int> StepStages { get; } = new();

    public PluginTraceTableFake(IEnumerable<FakeTraceRow> rows)
    {
        _rows = rows.ToDictionary(r => r.Id);
    }

    public int ClientsTaken;

    /// <summary>The ids deleted, one per per-record delete request that removed a row.</summary>
    public List<Guid> Deleted { get; } = new();

    /// <summary>Every per-record delete request sent, whether or not it removed a row.</summary>
    public int DeleteRequests;

    /// <summary>The created-on conditions of every list query, as sent.</summary>
    public List<ConditionExpression> CreatedOnConditions { get; } = new();

    public int Remaining
    {
        get { lock (_gate) return _rows.Count; }
    }

    public IReadOnlyCollection<FakeTraceRow> Rows
    {
        get { lock (_gate) return _rows.Values.ToList(); }
    }

    /// <summary>Client calls other than a read, a per-record delete or a dispose (a bulk delete, an Execute).</summary>
    public IReadOnlyList<string> OtherClientCalls
        => _client.Invocations
            .Select(i => i.Method.Name)
            .Where(n => n is not ("RetrieveMultipleAsync" or "DeleteAsync" or "DisposeAsync" or "Dispose"))
            .ToList();

    public PluginTraceService CreateService(TimeProvider clock)
    {
        _client
            .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueryBase q, CancellationToken _) => Retrieve(q));
        _client
            .Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid id, CancellationToken _) =>
            {
                Interlocked.Increment(ref DeleteRequests);
                lock (_gate)
                {
                    if (_rows.Remove(id)) Deleted.Add(id);
                }
                return Task.CompletedTask;
            });

        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Loose);
        pool
            .Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref ClientsTaken);
                return _client.Object;
            });
        pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(4);

        return new PluginTraceService(pool.Object, new InactiveFakeShakedownGuard(), NullLogger<PluginTraceService>.Instance, clock);
    }

    private EntityCollection Retrieve(QueryBase query)
    {
        lock (_gate)
        {
            if (query is FetchExpression fetch)
            {
                // The aggregate count: only the unfiltered form is answered; a filtered count is not
                // needed by these tests (ListAsync falls back to the page size when it fails).
                if (fetch.Query.Contains("<condition", StringComparison.Ordinal))
                {
                    throw new NotSupportedException("filtered count");
                }

                var row = new Entity("plugintracelog");
                row["count"] = new AliasedValue("plugintracelog", "plugintracelogid", _rows.Count);
                return new EntityCollection(new List<Entity> { row });
            }

            var expression = (QueryExpression)query;
            if (expression.EntityName == "sdkmessageprocessingstep")
            {
                return new EntityCollection(expression.Criteria.Conditions.Single().Values.Cast<Guid>().Where(StepStages.ContainsKey)
                    .Select(id => new Entity("sdkmessageprocessingstep", id) { ["stage"] = new OptionSetValue(StepStages[id]) }).ToList());
            }

            if (expression.Criteria.FilterOperator != LogicalOperator.And ||
                expression.Criteria.Filters.Any(f => f.FilterOperator != LogicalOperator.Or || f.Filters.Count > 0))
            {
                throw new NotSupportedException("a filter other than AND with one level of OR");
            }

            var conditions = expression.Criteria.Conditions.ToList();
            CreatedOnConditions.AddRange(conditions.Where(c => c.AttributeName == "createdon"));
            var top = expression.TopCount ?? int.MaxValue;
            var matches = _rows.Values
                .Where(r => conditions.All(c => Matches(r, c)))
                .Where(r => expression.Criteria.Filters.All(f => f.Conditions.Any(c => Matches(r, c))))
                .Take(top)
                .Select(r => new Entity("plugintracelog", r.Id) { ["createdon"] = r.CreatedOnUtc, ["typename"] = r.TypeName, ["pluginstepid"] = r.StepId })
                .ToList();
            return new EntityCollection(matches);
        }
    }

    private static bool Matches(FakeTraceRow row, ConditionExpression c) => (c.AttributeName, c.Operator) switch
    {
        ("typename", ConditionOperator.Like) => Like(row.TypeName, (string)c.Values[0]),
        ("typename", ConditionOperator.Equal) => Same(row.TypeName, (string)c.Values[0]),
        ("messagename", ConditionOperator.Equal) => Same(row.MessageName, (string)c.Values[0]),
        ("primaryentity", ConditionOperator.Equal) => Same(row.PrimaryEntity, (string)c.Values[0]),
        ("messagename", ConditionOperator.Like) => Like(row.MessageName, (string)c.Values[0]),
        ("primaryentity", ConditionOperator.Like) => Like(row.PrimaryEntity, (string)c.Values[0]),
        ("mode", ConditionOperator.Equal) => row.Mode == (int)c.Values[0],
        ("createdon", ConditionOperator.GreaterEqual) => row.CreatedOnUtc >= Utc((DateTime)c.Values[0]),
        ("createdon", ConditionOperator.LessThan) => row.CreatedOnUtc < Utc((DateTime)c.Values[0]),
        ("performanceexecutionduration", ConditionOperator.GreaterEqual) => row.DurationMs >= (int)c.Values[0],
        ("exceptiondetails", ConditionOperator.NotNull) => row.ExceptionDetails != null,
        ("exceptiondetails", ConditionOperator.Null) => row.ExceptionDetails == null,
        ("exceptiondetails", ConditionOperator.Equal) => row.ExceptionDetails == (string)c.Values[0],
        ("exceptiondetails", ConditionOperator.NotEqual) => row.ExceptionDetails != (string)c.Values[0],
        ("correlationid", ConditionOperator.Equal) => row.CorrelationId == (Guid)c.Values[0],
        _ => throw new NotSupportedException($"{c.AttributeName} {c.Operator}"),
    };

    // A value the fake cannot place as an instant is not guessed at.
    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => throw new NotSupportedException("a date with an unspecified kind"),
    };

    private static bool Same(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static bool Like(string? value, string pattern)
    {
        if (value is null) return false;
        // A character in brackets is itself; % and _ are wildcards.
        var regex = "^" + Regex.Replace(pattern, @"\[(.)\]|%|_|.", m => m.Value switch
        {
            "%" => ".*",
            "_" => ".",
            _ => Regex.Escape(m.Groups[1].Success ? m.Groups[1].Value : m.Value),
        }, RegexOptions.Singleline) + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }
}
