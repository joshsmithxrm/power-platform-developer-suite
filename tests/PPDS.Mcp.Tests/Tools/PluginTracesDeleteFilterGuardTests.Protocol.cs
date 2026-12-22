using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Server;
using PPDS.Mcp.Tools;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Mcp.Tests.Tools;

/// <summary>
/// Review of #1967, through a real MCP server: raw JSON-RPC lines, written as a client writes them, into the
/// SDK's own transport, binding and error handling, then the tool. A name the tool does not declare is
/// refused naming it (it used to be ignored, so the delete acted on more traces than the caller wrote); a
/// refusal reaches the client with its code, its message and the field (it used to arrive only as the SDK's
/// generic "An error occurred invoking ..."). The service is the real trace service over a faked table.
/// </summary>
public sealed partial class PluginTracesDeleteFilterGuardTests
{
    [Theory]
    [InlineData("""{"errorsOnly":true,"correlationId":"7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11"}""", "correlationId")]
    [InlineData("""{"errorsOnly":true,"TypeName":"Contoso"}""", "TypeName")]
    [InlineData("""{"filter":{"mode":"Async"},"errorsOnly":true}""", "filter")]
    [InlineData("""{"typeName":"Contoso","startDate":"2026-11-25T04:00:00Z"}""", "startDate")]
    [InlineData("""{"typeName":"Contoso","mode":"Async"}""", "mode")]
    [InlineData("""{"typeName":"Contoso","errorsonly":true}""", "errorsonly")]
    [InlineData("""{"ids":["7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11"],"id":"x"}""", "id")]
    [InlineData("""{"olderThanDays":7,"olderThan":"7d"}""", "olderThan")]
    public async Task Protocol_AnArgumentNameTheToolDoesNotDeclare_IsRefusedNamingIt_AndNothingIsDeleted(string arguments, string name)
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var (isError, text) = await server.CallAsync(arguments);

        isError.Should().BeTrue(text);
        var (code, message, field) = ClientPayload(text);
        code.Should().Be("Validation.InvalidValue");
        field.Should().Be(name);
        message.Should().Contain(name);
        server.Tool.ScopesCreated.Should().Be(0);
        server.Tool.Table.AssertUntouched();
    }

    [Theory]
    [InlineData("""{"typeName":""}""")]
    [InlineData("""{"typeName":"  ","messageName":""}""")]
    [InlineData("""{}""")]
    [InlineData("""{"errorsOnly":false}""")]
    public async Task Protocol_NoParameter_ReachesTheClientAsAtLeastOneParameterIsRequired(string arguments)
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var (isError, text) = await server.CallAsync(arguments);

        isError.Should().BeTrue(text);
        var (code, message, _) = ClientPayload(text);
        code.Should().Be("Validation.RequiredField");
        message.Should().Contain("At least one parameter is required");
        server.Tool.Table.AssertUntouched();
    }

    [Theory]
    [InlineData("""{"typeName":" ","errorsOnly":true}""", "typeName")]
    [InlineData("""{"typeName":"Contoso","messageName":""}""", "messageName")]
    [InlineData("""{"ids":["nope"]}""", "ids")]
    public async Task Protocol_ABlankOrUnreadableValue_ReachesTheClientNamingTheField(string arguments, string name)
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var (isError, text) = await server.CallAsync(arguments);

        isError.Should().BeTrue(text);
        var (code, _, field) = ClientPayload(text);
        code.Should().Be("Validation.InvalidValue");
        field.Should().Be(name);
        server.Tool.Table.AssertUntouched();
    }

    [Theory]
    [InlineData("""{"typeName":"Contoso.Plugins.AccountCreate"}""", 1)]
    [InlineData("""{"typeName":"Contoso.Plugins.AccountCreate","confirmEnvironment":"https://fixture.example.test"}""", 1)]
    [InlineData("""{"errorsOnly":true}""", 2)]
    [InlineData("""{"typeName":"Contoso.Plugins.ContactUpdate","errorsOnly":true}""", 1)]
    public async Task Protocol_DeclaredArguments_StillDeleteOnlyTheirMatches(string arguments, int deleted)
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var (isError, text) = await server.CallAsync(arguments);

        isError.Should().BeFalse(text);
        text.Should().Contain($"\"deletedCount\":{deleted}");
        server.Tool.Table.RemainingTypeNames.Should().HaveCount(4 - deleted);
    }

    /// <summary>
    /// A known limit, not a guarantee: the SDK reads the arguments into a dictionary before the tool runs, and
    /// a name given twice keeps its last value, so the tool cannot see the first one to refuse it. This pins
    /// what happens today (the delete acts on the last value) so that a change in the SDK shows up here.
    /// </summary>
    [Fact]
    public async Task Protocol_AnArgumentGivenTwice_KeepsItsLastValue_TheToolCannotSeeTheFirst()
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var (isError, text) = await server.CallAsync("""{"typeName":"Fabrikam.Sync","typeName":"Contoso.Plugins.AccountCreate"}""");

        isError.Should().BeFalse(text);
        text.Should().Contain("\"deletedCount\":1");
        server.Tool.Table.RemainingTypeNames.Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate", "Fabrikam.Audit", "Fabrikam.Sync");
    }

    [Fact]
    public async Task Protocol_TheRequestContextIsNotPartOfTheToolSchema()
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var schema = await server.ListToolSchemaAsync();

        using var document = JsonDocument.Parse(schema);
        document.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("ids", "olderThanDays", "typeName", "messageName", "primaryEntity", "errorsOnly", "confirmEnvironment");
    }

    /// <summary>
    /// The error text the client receives: the SDK's prefix, then the tool's structured payload (code,
    /// message, context). Before this change the text stopped after the prefix's tool name.
    /// </summary>
    private static (string? Code, string? Message, string? Field) ClientPayload(string text)
    {
        const string prefix = "An error occurred invoking 'ppds_plugin_traces_delete': ";
        text.Should().StartWith(prefix);
        return ParsePayload(text[prefix.Length..]);
    }

    /// <summary>A real MCP server over in-memory pipes, driven with raw JSON-RPC lines.</summary>
    private sealed class ProtocolFixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Pipe _requests = new();
        private readonly Pipe _responses = new();
        private IMcpServer _server = null!;
        private Task _serverTask = null!;
        private Stream _toServer = null!;
        private StreamReader _fromServer = null!;
        private int _nextId = 1;

        public ToolFixture Tool { get; private set; } = null!;

        public static async Task<ProtocolFixture> CreateAsync()
        {
            var f = new ProtocolFixture { Tool = await ToolFixture.CreateAsync() };
            var method = typeof(PluginTracesDeleteTool).GetMethod(nameof(PluginTracesDeleteTool.ExecuteAsync))!;
            var collection = new McpServerPrimitiveCollection<McpServerTool> { McpServerTool.Create(method, f.Tool.Tool) };
            f._server = McpServerFactory.Create(
                new StreamServerTransport(f._requests.Reader.AsStream(), f._responses.Writer.AsStream()),
                new() { ServerInfo = new() { Name = "traces-delete-protocol-test", Version = "1" }, Capabilities = new() { Tools = new() { ToolCollection = collection } } });
            f._serverTask = f._server.RunAsync(f._lifetime.Token);
            f._toServer = f._requests.Writer.AsStream();
            f._fromServer = new StreamReader(f._responses.Reader.AsStream(), Encoding.UTF8);

            await f.RequestAsync("initialize",
                """{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}""");
            await f.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            return f;
        }

        /// <summary>Calls the tool with the arguments object written exactly as given.</summary>
        public async Task<(bool IsError, string Text)> CallAsync(string argumentsJson)
        {
            var response = await RequestAsync("tools/call",
                "{\"name\":\"ppds_plugin_traces_delete\",\"arguments\":" + argumentsJson + "}");
            var root = response;
            if (root.TryGetProperty("error", out var error))
            {
                return (true, error.GetProperty("message").GetString() ?? "");
            }

            var result = root.GetProperty("result");
            var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
            var text = result.GetProperty("content")[0].GetProperty("text").GetString() ?? "";
            return (isError, text);
        }

        public async Task<string> ListToolSchemaAsync()
        {
            var response = await RequestAsync("tools/list", "{}");
            return response.GetProperty("result").GetProperty("tools")[0].GetProperty("inputSchema").GetRawText();
        }

        private async Task<JsonElement> RequestAsync(string method, string paramsJson)
        {
            var id = _nextId++;
            await WriteLineAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{paramsJson}}}""");
            return await HangBackstop.WaitAsync(async token =>
            {
                while (true)
                {
                    var line = await _fromServer.ReadLineAsync(token) ?? throw new EndOfStreamException("The server closed its output.");
                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("id", out var got) && got.ValueKind == JsonValueKind.Number && got.GetInt32() == id)
                    {
                        return document.RootElement.Clone();
                    }
                }
            }, $"the MCP response to '{method}'");
        }

        private async Task WriteLineAsync(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await _toServer.WriteAsync(bytes);
            await _toServer.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException ex) when (_lifetime.IsCancellationRequested)
            {
                _serverTask.IsCanceled.Should().BeTrue(ex.Message);
            }
            finally
            {
                try
                {
                    await _server.DisposeAsync();
                }
                finally
                {
                    _toServer.Dispose();
                    _fromServer.Dispose();
                    Tool.Dispose();
                    _lifetime.Dispose();
                }
            }
        }
    }
}
