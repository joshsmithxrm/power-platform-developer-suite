using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Mcp.Infrastructure;

/// <summary>
/// Refuses a tool call with an argument name the tool does not declare (#2240), or a name given more than once (#2024),
/// before the call reaches any tool. A call to a tool that PPDS removed is answered with what to use instead.
/// </summary>
/// <remarks>
/// The ModelContextProtocol SDK (v0.2.0-preview.3) ignores an undeclared name and keeps the last value of a repeated
/// one, so a tool acts on something other than what the caller wrote. By the time a tool runs, the arguments are a
/// dictionary and a repeated name can no longer be seen. The message read from the transport still has the text as sent,
/// so the check is here, once for every tool.
/// </remarks>
internal sealed class StrictArgumentsTransport : ITransport
{
    private readonly ITransport _inner;
    private readonly ILogger _logger;
    private readonly Dictionary<string, HashSet<string>> _declared;
    private readonly Channel<JsonRpcMessage> _accepted = Channel.CreateUnbounded<JsonRpcMessage>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _pump;

    /// <summary>Starts checking the messages of <paramref name="inner"/> against <paramref name="tools"/>.</summary>
    /// <param name="inner">The transport to read from and answer on. It is disposed with this one.</param>
    /// <param name="tools">Every tool the server offers. Their input schemas name the accepted arguments.</param>
    /// <param name="logger">Records a call that could not be read or answered.</param>
    public StrictArgumentsTransport(ITransport inner, IEnumerable<McpServerTool> tools, ILogger? logger = null)
    {
        _inner = inner;
        _logger = logger ?? NullLogger.Instance;
        _declared = tools.ToDictionary(t => t.ProtocolTool.Name, t => ArgumentNames(t.ProtocolTool.InputSchema), StringComparer.Ordinal);
        _pump = PumpAsync();
    }

    /// <inheritdoc />
    public ChannelReader<JsonRpcMessage> MessageReader => _accepted.Reader;

    /// <inheritdoc />
    public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        => _inner.SendMessageAsync(message, cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await _pump.ConfigureAwait(false);
    }

    private async Task PumpAsync()
    {
        Exception? failure = null;
        try
        {
            await foreach (var message in _inner.MessageReader.ReadAllAsync().ConfigureAwait(false))
            {
                if (message is JsonRpcRequest { Method: RequestMethods.ToolsCall } request && Refusal(request) is { } refusal)
                {
                    await AnswerAsync(refusal).ConfigureAwait(false);
                    continue;
                }

                await _accepted.Writer.WriteAsync(message).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // The server reads this from the channel and ends, as it does when the inner transport fails.
            failure = ex;
        }
        finally
        {
            _accepted.Writer.TryComplete(failure);
        }
    }

    private async Task AnswerAsync(JsonRpcResponse refusal)
    {
        try
        {
            await _inner.SendMessageAsync(refusal).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // As in the SDK, an answer that cannot be sent does not end the server.
            _logger.LogError(ex, "The refusal of a tool call could not be sent.");
        }
    }

    /// <summary>
    /// The answer to a call that is refused; null when it may run. A call that the check cannot read is refused too: one
    /// call must never end the server, and must not run unchecked.
    /// </summary>
    private JsonRpcResponse? Refusal(JsonRpcRequest request)
    {
        try
        {
            return Check(request);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A tool call could not be read and was refused.");
            return Answer(request, null, new PpdsException(ErrorCodes.Validation.InvalidValue,
                "This call could not be read; nothing was run. A text in it may be cut in the middle of a character, such as an emoji.", ex));
        }
    }

    private JsonRpcResponse? Check(JsonRpcRequest request)
    {
        if (request.Params is null)
            return null;

        // Written out and read again because a JsonObject cannot be asked for a repeated name.
        using var document = JsonDocument.Parse(request.Params.ToJsonString());
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        string? tool = null;
        JsonElement arguments = default;
        string? field = null;
        string? message = null;

        // The SDK matches these names without regard to case, so "Arguments" beside "arguments" is a repeat too.
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in document.RootElement.EnumerateObject())
        {
            if (!given.Add(part.Name))
                (field, message) = (part.Name, Repeated(part.Name));
            else if (part.Name.Equals("name", StringComparison.OrdinalIgnoreCase))
                tool = part.Value.ValueKind == JsonValueKind.String ? part.Value.GetString() : null;
            else if (part.Name.Equals("arguments", StringComparison.OrdinalIgnoreCase))
                arguments = part.Value;
        }

        // Before the tool is looked up: of two tool names, the SDK runs the last.
        if (message is not null)
            return Invalid(request, tool, field!, message);

        // A tool the server does not have is the SDK's to answer, unless PPDS removed it and knows what to use instead.
        if (tool is null || !_declared.TryGetValue(tool, out var declared))
            return tool is not null && RemovedTools.Refusal(tool) is { } removed ? Answer(request, tool, removed) : null;

        if (arguments.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var argument in arguments.EnumerateObject())
            {
                if (!declared.Contains(argument.Name))
                    (field, message) = (argument.Name, Undeclared(argument.Name, declared));
                else if (!seen.Add(argument.Name))
                    (field, message) = (argument.Name, Repeated(argument.Name));
                else
                    continue;
                break;
            }
        }

        return message is null ? null : Invalid(request, tool, field!, message);
    }

    private static JsonRpcResponse Invalid(JsonRpcRequest request, string? tool, string field, string message)
        => Answer(request, tool, new PpdsValidationException(field, message) { Context = new Dictionary<string, object> { ["field"] = field } });

    /// <summary>An answer in the shape the SDK gives a tool's own error.</summary>
    private static JsonRpcResponse Answer(JsonRpcRequest request, string? tool, PpdsException error)
    {
        var result = new CallToolResponse
        {
            IsError = true,
            Content = [new Content { Type = "text", Text = $"An error occurred invoking {(tool is null ? "the tool" : $"'{tool}'")}: {McpToolErrorHelper.StructuredError(error)}" }],
        };
        return new JsonRpcResponse
        {
            Id = request.Id,
            Result = JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions),
        };
    }

    private static string Repeated(string name) => $"'{name}' is given more than once; nothing was run. Give it once.";

    private static string Undeclared(string name, HashSet<string> declared)
        => $"'{name}' is not a parameter of this tool; nothing was run. " +
           (declared.Count == 0 ? "The tool takes none." : $"Parameters (exact spelling): {string.Join(", ", declared)}.");

    private static HashSet<string> ArgumentNames(JsonElement schema)
        => schema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
            : [];
}
