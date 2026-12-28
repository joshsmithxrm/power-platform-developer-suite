using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PPDS.Tests.Shared;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>A real MCP server over in-memory pipes, driven with raw JSON-RPC lines, written as a client writes them.</summary>
internal sealed class RawMcpServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly IMcpServer _server;
    private readonly Task _serverTask;
    private readonly Stream _toServer;
    private readonly StreamReader _fromServer;
    private int _nextId = 1;

    private RawMcpServer(Func<ITransport, IMcpServer> create)
    {
        var requests = new Pipe();
        var responses = new Pipe();
        _server = create(new StreamServerTransport(requests.Reader.AsStream(), responses.Writer.AsStream()));
        _serverTask = _server.RunAsync(_lifetime.Token);
        _toServer = requests.Writer.AsStream();
        _fromServer = new StreamReader(responses.Reader.AsStream(), Encoding.UTF8);
    }

    /// <summary>Starts the server that <paramref name="create"/> makes on the given transport, and shakes hands.</summary>
    public static async Task<RawMcpServer> StartAsync(Func<ITransport, IMcpServer> create)
    {
        var raw = new RawMcpServer(create);
        await raw.RequestAsync("initialize",
            """{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}""");
        await raw.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        return raw;
    }

    /// <summary>Calls a tool with the arguments object written exactly as given.</summary>
    public Task<(bool IsError, string Text)> CallAsync(string tool, string argumentsJson)
        => CallWithParamsAsync("{\"name\":\"" + tool + "\",\"arguments\":" + argumentsJson + "}");

    /// <summary>Sends a tool call with the whole params object written exactly as given.</summary>
    public async Task<(bool IsError, string Text)> CallWithParamsAsync(string paramsJson)
    {
        var response = await RequestAsync("tools/call", paramsJson);
        if (response.TryGetProperty("error", out var error))
        {
            return (true, error.GetProperty("message").GetString() ?? "");
        }

        var result = response.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var flag) && flag.GetBoolean();
        return (isError, result.GetProperty("content")[0].GetProperty("text").GetString() ?? "");
    }

    public async Task<IReadOnlyList<JsonElement>> ListToolsAsync()
        => [.. (await RequestAsync("tools/list", "{}")).GetProperty("result").GetProperty("tools").EnumerateArray()];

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
        await _toServer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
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
                _lifetime.Dispose();
            }
        }
    }
}
