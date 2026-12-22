using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Pooling;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// Issue 1823: <c>ppds_plugin_traces_delete</c> counted an empty <c>typeName</c>, <c>messageName</c> or
/// <c>primaryEntity</c> as a filter, and the shared service then deleted every trace. Blank values
/// alone now get the tool's "at least one parameter is required" refusal; a blank value beside anything
/// else is refused naming it (never dropped, which would widen the delete); a filter that restricts
/// nothing for another reason is refused by the service. The tool's service is the real
/// trace service over a faked trace table: no network.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class PluginTracesDeleteFilterGuardTests
{
    [Theory]
    [InlineData("", null, null, null)]
    [InlineData("   ", null, null, null)]
    [InlineData(null, "", null, null)]
    [InlineData(null, " ", null, null)]
    [InlineData(null, null, "", null)]
    [InlineData(null, null, "\t", null)]
    [InlineData("", " ", "", null)]
    [InlineData(null, null, null, false)]                  // errorsOnly false is no filter
    public async Task Delete_OnlyBlankFilterValues_IsRefusedAsNoParameter_AndNothingIsDeleted(
        string? typeName, string? messageName, string? primaryEntity, bool? errorsOnly)
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(
            typeName: typeName, messageName: messageName, primaryEntity: primaryEntity, errorsOnly: errorsOnly);

        var (code, message, _) = await RefusalAsync(act);
        code.Should().Be("Validation.RequiredField");
        message.Should().Contain("At least one parameter is required");
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("\u0421\u0447\u0435\u0442")]
    public async Task Delete_ATypeNameWithoutALetterFromAToZOrADigit_IsRefused_AndNothingIsDeleted(string typeName)
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(typeName: typeName);

        var message = (await act.Should().ThrowAsync<Exception>()).Which.Message;
        message.Should().Contain("Validation.InvalidValue").And.Contain("typeName").And.Contain("needs at least one letter from A to Z or a digit");
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    [Fact]
    public async Task Delete_ATypeName_DeletesOnlyTheMatchingTraces()
    {
        using var fixture = await ToolFixture.CreateAsync();

        var result = await fixture.Tool.ExecuteAsync(typeName: "Contoso.Plugins.AccountCreate");

        result.DeletedCount.Should().Be(1);
        fixture.Table.RemainingTypeNames.Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate", "Fabrikam.Audit", "Fabrikam.Sync");
        fixture.Table.DeleteRequests.Should().Be(1);
    }

    [Fact]
    public async Task Delete_APartOfATypeName_DeletesNothing()
    {
        using var fixture = await ToolFixture.CreateAsync();

        var result = await fixture.Tool.ExecuteAsync(typeName: "Contoso");

        result.DeletedCount.Should().Be(0);
        fixture.Table.DeleteRequests.Should().Be(0);
    }

    /// <summary>
    /// A blank value beside anything else is refused naming it. Before, an empty one was dropped from the
    /// filter (a wider delete than the one asked for) and a whitespace one went out as a <c>LIKE</c>
    /// condition on that whitespace; neither is what the caller meant.
    /// </summary>
    [Theory]
    [InlineData(" ", null, null, true, "typeName")]
    [InlineData("", null, null, false, "typeName")]
    [InlineData("\t", "Create", null, null, "typeName")]
    [InlineData("Contoso", " ", null, null, "messageName")]
    [InlineData("Contoso", null, "", null, "primaryEntity")]
    public async Task Delete_ABlankFilterValueBesideAnotherValue_IsRefusedNamingIt_AndNothingIsDeleted(
        string? typeName, string? messageName, string? primaryEntity, bool? errorsOnly, string field)
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(
            typeName: typeName, messageName: messageName, primaryEntity: primaryEntity, errorsOnly: errorsOnly);

        var (code, _, named) = await RefusalAsync(act);
        code.Should().Be("Validation.InvalidValue");
        named.Should().Be(field);
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    [Fact]
    public async Task Delete_ABlankTypeNameBesideIds_IsRefusedNamingIt_AndNothingIsDeleted()
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(ids: [Guid.NewGuid().ToString()], typeName: "");

        (await RefusalAsync(act)).Field.Should().Be("typeName");
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    [Fact]
    public async Task Delete_ABlankTypeNameBesideOlderThanDays_IsRefusedNamingIt_AndNothingIsDeleted()
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(olderThanDays: 7, typeName: " ");

        (await RefusalAsync(act)).Field.Should().Be("typeName");
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    [Fact]
    public async Task Delete_AnEmptyIdsArrayAlone_IsRefusedAsNoParameter_AndNothingIsDeleted()
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(ids: []);

        (await RefusalAsync(act)).Message.Should().Contain("At least one parameter is required");
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("7d5b0f7e0d5c4bb19a7e0c7f1f9d2a11")]
    public async Task Delete_AnIdThatCannotBeRead_IsRefused_AndNothingIsDeleted(string id)
    {
        using var fixture = await ToolFixture.CreateAsync();

        Func<Task> act = () => fixture.Tool.ExecuteAsync(ids: [id]);

        (await RefusalAsync(act)).Field.Should().Be("ids");
        fixture.ScopesCreated.Should().Be(0);
        fixture.Table.AssertUntouched();
    }

    /// <summary>The tool's refusal as the MCP client receives it: code, message and the field named.</summary>
    internal static async Task<(string? Code, string? Message, string? Field)> RefusalAsync(Func<Task> act)
    {
        var ex = (await act.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which;
        return ParsePayload(ex.Message);
    }

    internal static (string? Code, string? Message, string? Field) ParsePayload(string json)
    {
        using var payload = System.Text.Json.JsonDocument.Parse(json);
        var root = payload.RootElement;
        string? field = root.TryGetProperty("context", out var context) && context.TryGetProperty("field", out var f)
            ? f.GetString() : null;
        return (root.GetProperty("errorCode").GetString(), root.GetProperty("userMessage").GetString(), field);
    }

    [Fact]
    public async Task Delete_ErrorsOnlyWithAValidTypeName_DeletesOnlyTheMatchingTracesWithAnException()
    {
        using var fixture = await ToolFixture.CreateAsync();

        var result = await fixture.Tool.ExecuteAsync(typeName: "Contoso.Plugins.ContactUpdate", errorsOnly: true);

        result.DeletedCount.Should().Be(1);
        fixture.Table.RemainingTypeNames.Should().BeEquivalentTo("Contoso.Plugins.AccountCreate", "Fabrikam.Audit", "Fabrikam.Sync");
    }

    [Fact]
    public async Task Delete_ErrorsOnlyAlone_DeletesOnlyTheTracesWithAnException()
    {
        using var fixture = await ToolFixture.CreateAsync();

        var result = await fixture.Tool.ExecuteAsync(errorsOnly: true);

        result.DeletedCount.Should().Be(2);
        fixture.Table.RemainingTypeNames.Should().BeEquivalentTo("Contoso.Plugins.AccountCreate", "Fabrikam.Audit");
    }

    // ─── Fixture ────────────────────────────────────────────────────────────────

    private sealed class TraceTable
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, (string TypeName, string? Exception)> _rows = new()
        {
            [Guid.NewGuid()] = ("Contoso.Plugins.AccountCreate", null),
            [Guid.NewGuid()] = ("Contoso.Plugins.ContactUpdate", "boom"),
            [Guid.NewGuid()] = ("Fabrikam.Audit", ""), // what Dataverse stores for a successful run (#2364)
            [Guid.NewGuid()] = ("Fabrikam.Sync", "err"),
        };
        private readonly Mock<IPooledClient> _client = new(MockBehavior.Loose);

        public int ClientsTaken;
        public int DeleteRequests;

        public IEnumerable<string> RemainingTypeNames
        {
            get { lock (_gate) return _rows.Values.Select(r => r.TypeName).ToList(); }
        }

        public void AssertUntouched()
        {
            ClientsTaken.Should().Be(0);
            DeleteRequests.Should().Be(0);
            _client.Invocations.Should().BeEmpty();
            RemainingTypeNames.Should().HaveCount(4);
        }

        public IPluginTraceService CreateService()
        {
            _client
                .Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((QueryBase q, CancellationToken _) => Retrieve(q));
            _client
                .Setup(c => c.DeleteAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((string _, Guid id, CancellationToken _) =>
                {
                    Interlocked.Increment(ref DeleteRequests);
                    lock (_gate) _rows.Remove(id);
                    return Task.CompletedTask;
                });
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Loose);
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    Interlocked.Increment(ref ClientsTaken);
                    return _client.Object;
                });
            pool.Setup(p => p.GetTotalRecommendedParallelism()).Returns(4);
            return new PluginTraceService(pool.Object, Mock.Of<IShakedownGuard>(), NullLogger<PluginTraceService>.Instance);
        }

        private EntityCollection Retrieve(QueryBase query)
        {
            if (query is FetchExpression)
            {
                throw new NotSupportedException("count");
            }

            var criteria = ((QueryExpression)query).Criteria;
            var conditions = criteria.Conditions.ToList();
            criteria.Filters.Should().OnlyContain(f => f.FilterOperator == LogicalOperator.Or && f.Filters.Count == 0);
            lock (_gate)
            {
                return new EntityCollection(_rows
                    .Where(r => conditions.All(c => Matches(r.Value, c)))
                    .Where(r => criteria.Filters.All(f => f.Conditions.Any(c => Matches(r.Value, c))))
                    .Select(r => new Entity("plugintracelog", r.Key) { ["typename"] = r.Value.TypeName })
                    .ToList());
            }
        }

        private static bool Matches((string TypeName, string? Exception) row, ConditionExpression c) => (c.AttributeName, c.Operator) switch
        {
            ("typename", ConditionOperator.Equal) => string.Equals(row.TypeName, (string)c.Values[0], StringComparison.OrdinalIgnoreCase),
            ("typename", ConditionOperator.Like) => System.Text.RegularExpressions.Regex.IsMatch(row.TypeName,
                "^" + System.Text.RegularExpressions.Regex.Escape((string)c.Values[0]).Replace("%", ".*").Replace("_", ".") + "$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            ("exceptiondetails", ConditionOperator.NotNull) => row.Exception != null,
            ("exceptiondetails", ConditionOperator.NotEqual) => row.Exception != (string)c.Values[0],
            _ => throw new NotSupportedException($"{c.AttributeName} {c.Operator}"),
        };
    }

    private sealed class ToolFixture : IDisposable
    {
        private readonly string _directory;
        private readonly ProfileStore _store;
        private readonly McpToolContext _context;
        private readonly IPluginTraceService _service;
        private int _scopes;

        public TraceTable Table { get; } = new();
        public PluginTracesDeleteTool Tool { get; }
        public int ScopesCreated => _scopes;

        private ToolFixture()
        {
            _directory = Path.Combine(Path.GetTempPath(), "ppds-traces-delete-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
            _service = Table.CreateService();
            _context = new McpToolContext(_store,
                new Mock<ISecureCredentialStore>(MockBehavior.Strict).Object, new McpSessionOptions { ReadOnly = false })
            {
                ServiceProviderFactory = (_, target, acknowledgements, _) =>
                {
                    Interlocked.Increment(ref _scopes);
                    var config = new Mock<IEnvironmentConfigService>();
                    config.Setup(c => c.GetConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync(new EnvironmentConfig { Url = "https://fixture.example.test", Type = EnvironmentType.Development });
                    return new ServiceCollection()
                        .AddSingleton(config.Object)
                        .AddSingleton<IEnvironmentConfirmationService>(new EnvironmentConfirmationService(Mock.Of<IShakedownGuard>(), target, config.Object, acknowledgements))
                        .AddSingleton(_service)
                        .BuildServiceProvider();
                }
            };
            Tool = new PluginTracesDeleteTool(_context);
        }

        public static async Task<ToolFixture> CreateAsync()
        {
            var fixture = new ToolFixture();
            try
            {
                await fixture._store.SaveAsync(new ProfileCollection
                {
                    ActiveProfileIndex = 1,
                    Profiles = [new AuthProfile { Index = 1, Name = "fixture", Environment = new() { Url = "https://fixture.example.test" } }]
                });
                await fixture._context.InitializeAsync();
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _context.Dispose();
            _store.Dispose();
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
    }
}
