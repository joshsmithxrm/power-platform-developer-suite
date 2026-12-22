using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Services.Query;
using PPDS.Dataverse.Query;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tools;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// SQL that writes is refused, and a target that does not exist is a not-found code (#1719), never
/// <c>Operation.Internal</c> or a normal-looking result. Each tool is invoked in-process against fakes; no Dataverse.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RefusedWriteAndNotFoundTests
{
    private const string RecordId = "11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task SqlThatWrites_IsRefused()
    {
        var tds = new Mock<ITdsQueryExecutor>(MockBehavior.Strict);
        using var fixture = await ToolFixture.CreateAsync(
            configure: s => s.AddSingleton<ISqlQueryService>(new SqlQueryService(tds.Object)));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new QuerySqlTool(fixture.Context).ExecuteAsync("DELETE FROM account WHERE name = 'x'"));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Query.TdsIncompatible, code);
        Assert.Contains("read-only", message);
        tds.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("SELECT name FROM account", 100, "SELECT TOP 101  name FROM account", 100)]
    [InlineData("SELECT TOP 90000 name FROM account", 9000, "SELECT TOP 5001 name FROM account", 5000)]
    public async Task Sql_IsRunByDataverse_WithTheToolsRowLimit(string sql, int maxRows, string sent, int limit)
    {
        var tds = new Mock<ITdsQueryExecutor>(MockBehavior.Strict);
        tds.Setup(x => x.ExecuteSqlAsync(sent, limit, It.IsAny<CancellationToken>())).ReturnsAsync(PPDS.Dataverse.Query.QueryResult.Empty("account"));
        using var fixture = await ToolFixture.CreateAsync(
            configure: s => s.AddSingleton<ISqlQueryService>(new SqlQueryService(tds.Object)));

        var result = await new QuerySqlTool(fixture.Context).ExecuteAsync(sql, maxRows);

        Assert.Null(result.ExecutedFetchXml);
        tds.VerifyAll();
    }

    [Fact]
    public async Task PluginTracesGet_UnknownId_IsOperationNotFound_WithTheIdInContext()
    {
        var service = new Mock<IPluginTraceService>(MockBehavior.Strict);
        PluginTraceDetail? none = null;
        service.Setup(s => s.GetAsync(Guid.Parse(RecordId), It.IsAny<CancellationToken>())).ReturnsAsync(none);
        using var fixture = await ToolFixture.CreateAsync(configure: s => s.AddSingleton(service.Object));

        var ex = await Assert.ThrowsAsync<McpException>(
            () => new PluginTracesGetTool(fixture.Context).ExecuteAsync(RecordId));

        var (code, message) = Parse(ex);
        Assert.Equal(ErrorCodes.Operation.NotFound, code);
        Assert.Equal("Plugin trace not found.", message);
        Assert.Equal(RecordId, Context(ex, "traceId"));
    }

    private static (string? Code, string? Message) Parse(McpException ex)
    {
        using var payload = JsonDocument.Parse(ex.Message);
        return (payload.RootElement.GetProperty("errorCode").GetString(),
            payload.RootElement.GetProperty("userMessage").GetString());
    }

    private static string? Context(McpException ex, string key)
    {
        using var payload = JsonDocument.Parse(ex.Message);
        return payload.RootElement.GetProperty("context").GetProperty(key).GetString();
    }

    private sealed class ToolFixture : IDisposable
    {
        private readonly string _tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        private readonly string _directory;
        private readonly ProfileStore _store;
        private readonly McpToolContext _context;
        private bool _disposed;

        public McpToolContext Context => _context;
        private ToolFixture(Action<IServiceCollection> configure)
        {
            _directory = Path.Combine(_tempRoot, "ppds-readonly-notfound-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
            _context = new McpToolContext(_store,
                new Mock<ISecureCredentialStore>(MockBehavior.Strict).Object, new McpSessionOptions())
            {
                ServiceProviderFactory = (_, _) =>
                {
                    var services = new ServiceCollection();
                    configure(services);
                    return services.BuildServiceProvider();
                }
            };
        }

        public static async Task<ToolFixture> CreateAsync(Action<IServiceCollection> configure)
        {
            var fixture = new ToolFixture(configure);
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
            if (_disposed) return;
            _disposed = true;
            _context.Dispose();
            _store.Dispose();
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(_directory)), _tempRoot, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
    }
}
