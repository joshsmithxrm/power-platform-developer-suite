using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Server;
using PPDS.Mcp.Infrastructure;
using PPDS.Mcp.Tests.Infrastructure;
using PPDS.Mcp.Tools;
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

    /// <summary>The delete used to act on the last value of a name given twice (#2024).</summary>
    [Fact]
    public async Task Protocol_AnArgumentGivenTwice_IsRefusedNamingIt_AndNothingIsDeleted()
    {
        await using var server = await ProtocolFixture.CreateAsync();

        var (isError, text) = await server.CallAsync("""{"typeName":"Fabrikam.Sync","typeName":"Contoso.Plugins.AccountCreate"}""");

        isError.Should().BeTrue(text);
        var (code, message, field) = ClientPayload(text);
        code.Should().Be("Validation.InvalidValue");
        field.Should().Be("typeName");
        message.Should().Contain("more than once");
        server.Tool.ScopesCreated.Should().Be(0);
        server.Tool.Table.AssertUntouched();
    }

    [Fact]
    public async Task Protocol_TheToolSchemaNamesItsArguments()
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

    /// <summary>The tool behind a real MCP server with PPDS's check on argument names, driven with raw JSON-RPC lines.</summary>
    private sealed class ProtocolFixture : IAsyncDisposable
    {
        private RawMcpServer _raw = null!;

        public ToolFixture Tool { get; private set; } = null!;

        public static async Task<ProtocolFixture> CreateAsync()
        {
            var tool = await ToolFixture.CreateAsync();
            var method = typeof(PluginTracesDeleteTool).GetMethod(nameof(PluginTracesDeleteTool.ExecuteAsync))!;
            var collection = new McpServerPrimitiveCollection<McpServerTool> { McpServerTool.Create(method, tool.Tool) };
            var raw = await RawMcpServer.StartAsync(transport => McpServerFactory.Create(
                new StrictArgumentsTransport(transport, collection),
                new() { ServerInfo = new() { Name = "traces-delete-protocol-test", Version = "1" }, Capabilities = new() { Tools = new() { ToolCollection = collection } } }));
            return new ProtocolFixture { Tool = tool, _raw = raw };
        }

        /// <summary>Calls the tool with the arguments object written exactly as given.</summary>
        public Task<(bool IsError, string Text)> CallAsync(string argumentsJson) => _raw.CallAsync("ppds_plugin_traces_delete", argumentsJson);

        public async Task<string> ListToolSchemaAsync() => (await _raw.ListToolsAsync())[0].GetProperty("inputSchema").GetRawText();

        public async ValueTask DisposeAsync()
        {
            await _raw.DisposeAsync();
            Tool.Dispose();
        }
    }
}
