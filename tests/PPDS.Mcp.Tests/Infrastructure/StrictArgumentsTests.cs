using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// #2240, #2024: a tool call with an argument name the tool does not declare, or a name given twice, is refused before
/// the tool runs. The server is the one the program registers, with every tool; only its transport and the connection
/// are the test's.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StrictArgumentsTests
{
    [Fact]
    public async Task EveryTool_RefusesAnUndeclaredName_AndNamesTheOnesItTakes()
    {
        await using var fixture = await Fixture.CreateAsync();
        var tools = await fixture.Server.ListToolsAsync();
        tools.Should().HaveCount(typeof(McpToolBase).Assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Count(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)).And.NotBeEmpty();

        foreach (var tool in tools)
        {
            var name = tool.GetProperty("name").GetString()!;

            var (isError, text) = await fixture.Server.CallAsync(name, """{"notAParameter":1}""");

            isError.Should().BeTrue(name);
            var (code, message, field) = Refusal(name, text);
            code.Should().Be("Validation.InvalidValue");
            field.Should().Be("notAParameter");
            message.Should().Contain("'notAParameter' is not a parameter of this tool; nothing was run.");
            foreach (var declared in Declared(tool))
                message.Should().Contain(declared, name);
        }

        fixture.ScopesCreated.Should().Be(0);
    }

    [Fact]
    public async Task EveryTool_RefusesANameGivenTwice()
    {
        await using var fixture = await Fixture.CreateAsync();

        foreach (var tool in await fixture.Server.ListToolsAsync())
        {
            var name = tool.GetProperty("name").GetString()!;
            foreach (var declared in Declared(tool))
            {
                var (isError, text) = await fixture.Server.CallAsync(name, $$"""{"{{declared}}":null,"{{declared}}":null}""");

                isError.Should().BeTrue($"{name} {declared}");
                var (code, message, field) = Refusal(name, text);
                code.Should().Be("Validation.InvalidValue");
                field.Should().Be(declared);
                message.Should().Be($"'{declared}' is given more than once; nothing was run. Give it once.");
            }
        }

        fixture.ScopesCreated.Should().Be(0);
    }

    [Theory]
    // The case of a letter, and the same name written with a JSON escape.
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"NameFilter":"A"}}""", "NameFilter", "is not a parameter")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"nameFilter":"A","\u006eameFilter":"B"}}""", "nameFilter", "more than once")]
    // The SDK reads "Arguments" as "arguments".
    [InlineData("""{"name":"ppds_plugins_list","Arguments":{"nope":"A"}}""", "nope", "is not a parameter")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"nameFilter":"A"},"arguments":{}}""", "arguments", "more than once")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"nameFilter":"A"},"Arguments":{}}""", "Arguments", "more than once")]
    [InlineData("""{"name":"ppds_plugins_list","name":"ppds_plugins_list","arguments":{}}""", "name", "more than once")]
    public async Task OtherSpellingsOfTheSameMistake_AreRefused(string call, string field, string reason)
    {
        await using var fixture = await Fixture.CreateAsync();

        var (isError, text) = await fixture.Server.CallWithParamsAsync(call);

        isError.Should().BeTrue(text);
        var refusal = Refusal("ppds_plugins_list", text);
        refusal.Field.Should().Be(field);
        refusal.Message.Should().Contain(reason);
        fixture.ScopesCreated.Should().Be(0);
    }

    [Theory]
    [InlineData("""{"name":"ppds_plugins_list"}""")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":null}""")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{}}""")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"nameFilter":"A"},"_meta":{"progressToken":"t"}}""")]
    public async Task ACallWithOnlyDeclaredNames_ReachesTheTool_AlsoAfterARefusal(string call)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Server.CallAsync("ppds_plugins_list", """{"nope":1}""");
        fixture.ScopesCreated.Should().Be(0);

        await fixture.Server.CallWithParamsAsync(call);

        fixture.ScopesCreated.Should().Be(1);
    }

    /// <summary>JavaScript sends half an emoji when it cuts a text in the middle of one. It ended the whole server.</summary>
    [Theory]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"nameFilter":"A \ud83d"}}""")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{"\ud83d":"A"}}""")]
    [InlineData("""{"name":"ppds_plugins_list\ud83d","arguments":{}}""")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{},"\ud83d":1}""")]
    [InlineData("""{"name":"ppds_plugins_list","arguments":{},"_meta":{"a":"\ud83d"}}""")]
    public async Task ACallThatCannotBeRead_IsRefusedAlone_AndTheNextOneRuns(string call)
    {
        await using var fixture = await Fixture.CreateAsync();

        var (isError, text) = await fixture.Server.CallWithParamsAsync(call);

        isError.Should().BeTrue();
        text.Should().Contain("Validation.InvalidValue").And.Contain("This call could not be read; nothing was run.");
        fixture.ScopesCreated.Should().Be(0);
        await fixture.Server.CallAsync("ppds_plugins_list", """{"nameFilter":"A \ud83d\ude00"}""");
        fixture.ScopesCreated.Should().Be(1);
    }

    /// <summary>The SDK runs the last of two tool names, so the first must not decide what is checked.</summary>
    [Theory]
    [InlineData("""{"name":"ppds_nothing","name":"ppds_plugins_list","arguments":{"nope":1}}""", "name")]
    [InlineData("""{"name":null,"Name":"ppds_plugins_list","arguments":{"nope":1}}""", "Name")]
    public async Task ASecondToolName_IsRefused_WhateverTheFirstIs(string call, string field)
    {
        await using var fixture = await Fixture.CreateAsync();

        var (isError, text) = await fixture.Server.CallWithParamsAsync(call);

        isError.Should().BeTrue();
        using var payload = JsonDocument.Parse(text[text.IndexOf('{')..]);
        payload.RootElement.GetProperty("userMessage").GetString().Should().Be($"'{field}' is given more than once; nothing was run. Give it once.");
        payload.RootElement.GetProperty("context").GetProperty("field").GetString().Should().Be(field);
        fixture.ScopesCreated.Should().Be(0);
    }

    [Fact]
    public async Task AnUnknownTool_IsLeftToTheSdk()
    {
        await using var fixture = await Fixture.CreateAsync();

        var (isError, text) = await fixture.Server.CallAsync("ppds_nothing", """{"a":1,"a":2}""");

        isError.Should().BeTrue();
        text.Should().Contain("ppds_nothing").And.NotContain("more than once");
    }

    [Fact]
    public async Task ARemovedTool_SaysWhatToUseInstead_WhateverItsArguments()
    {
        await using var fixture = await Fixture.CreateAsync();

        foreach (var removed in RemovedTools.All)
        {
            foreach (var arguments in new[] { "{}", """{"a":1,"a":2}""" })
            {
                var (isError, text) = await fixture.Server.CallAsync(removed.Name, arguments);

                isError.Should().BeTrue(removed.Name);
                using var payload = JsonDocument.Parse(text[text.IndexOf('{')..]);
                payload.RootElement.GetProperty("errorCode").GetString().Should().Be("Operation.NotSupported");
                payload.RootElement.GetProperty("userMessage").GetString().Should()
                    .Be("PPDS 2.0 removed this tool; nothing was run. " + removed.Instead);
            }
        }

        fixture.ScopesCreated.Should().Be(0);
    }

    private static string[] Declared(JsonElement tool)
        => tool.GetProperty("inputSchema").TryGetProperty("properties", out var properties)
            ? [.. properties.EnumerateObject().Select(p => p.Name)]
            : [];

    private static (string? Code, string? Message, string? Field) Refusal(string tool, string text)
    {
        var prefix = $"An error occurred invoking '{tool}': ";
        text.Should().StartWith(prefix);
        using var payload = JsonDocument.Parse(text[prefix.Length..]);
        var root = payload.RootElement;
        return (root.GetProperty("errorCode").GetString(), root.GetProperty("userMessage").GetString(),
            root.GetProperty("context").GetProperty("field").GetString());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-strict-arguments-" + Guid.NewGuid().ToString("N"));
        private ProfileStore _store = null!;
        private ServiceProvider _provider = null!;
        private int _scopes;

        public RawMcpServer Server { get; private set; } = null!;

        public int ScopesCreated => _scopes;

        public static async Task<Fixture> CreateAsync()
        {
            const string url = "https://fixture.example.test";
            var f = new Fixture();
            Directory.CreateDirectory(f._directory);
            f._store = new ProfileStore(Path.Combine(f._directory, "profiles.json"));
            await f._store.SaveAsync(new() { ActiveProfileIndex = 1, Profiles = [new() { Index = 1, Name = "fixture", Environment = new() { Url = url } }] });
            var context = new McpToolContext(f._store, Mock.Of<ISecureCredentialStore>(), new McpSessionOptions())
            {
                ServiceProviderFactory = (_, _) =>
                {
                    Interlocked.Increment(ref f._scopes);
                    throw new InvalidOperationException("The test has no connection.");
                }
            };
            await context.InitializeAsync();

            f.Server = await RawMcpServer.StartAsync(transport =>
            {
                f._provider = new ServiceCollection().AddLogging().AddSingleton(context).AddPpdsMcpServer(_ => transport).BuildServiceProvider();
                return f._provider.GetRequiredService<IMcpServer>();
            });
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await _provider.DisposeAsync();
            _store.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }
}
