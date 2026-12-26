using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nerdbank.Streams;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.Services.PluginTraces;
using PPDS.Tests.Shared;
using StreamJsonRpc;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve.Handlers;

/// <summary>
/// Round 2 of issues 1939 and 1823, at the daemon's wire: real JSON text, framed as the daemon frames
/// it, through its own <see cref="SystemTextJsonFormatter"/> and method binding into the delete
/// handler, the path a client's bytes take. A typed criterion (mode, start date, end date, correlation
/// id) that is present but blank or unreadable, and a filter property the delete does not recognise,
/// are refused naming the field, also beside a valid criterion; an omitted one stays absent. Every
/// refusal is checked to have connected to nothing, read nothing and deleted nothing.
/// </summary>
public sealed partial class PluginTracesDeleteFilterRpcTests
{
    // ─── A typed criterion that is present but blank or unreadable ───────────────

    [Theory]
    [InlineData("mode", "\"\"")]
    [InlineData("mode", "\"   \"")]
    [InlineData("mode", "\"Sideways\"")]
    [InlineData("mode", "5")]                            // not a string at all
    [InlineData("startDate", "\"\"")]
    [InlineData("startDate", "\" \"")]
    [InlineData("startDate", "\"2026-11-25\"")]
    [InlineData("startDate", "\"2026-11-25T04:00:00\"")]
    [InlineData("endDate", "\"\"")]
    [InlineData("endDate", "\"\\t\"")]
    [InlineData("endDate", "\"not a date\"")]
    [InlineData("correlationId", "\"\"")]
    [InlineData("correlationId", "\"  \"")]
    [InlineData("correlationId", "\"nope\"")]
    [InlineData("messageName", "\"\"")]
    [InlineData("messageName", "\"  \"")]
    [InlineData("primaryEntity", "\"\\t\"")]
    public async Task Wire_ATypedCriterionPresentButBlankOrUnreadable_BesideAValidOne_IsRefused(string field, string json)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", WithContoso(field, json));

        AssertRefusedBeforeConnecting(response, rpc, "filter." + field, allowBindingError: json == "5");
    }

    // ─── A property given more than once: refused, never bound last-wins ─────────

    /// <summary>
    /// Review of #1967: a repeated name was bound last-wins, so <c>"mode":"Async","mode":null</c> dropped
    /// the mode and every Contoso trace was deleted. Every field, repeated with null or another value.
    /// </summary>
    [Theory]
    [InlineData("mode", "\"Async\"", "null")]
    [InlineData("mode", "\"Async\"", "\"Sync\"")]
    [InlineData("messageName", "\"Create\"", "null")]
    [InlineData("primaryEntity", "\"account\"", "null")]
    [InlineData("hasException", "true", "null")]
    [InlineData("hasException", "true", "false")]
    [InlineData("correlationId", "\"7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11\"", "null")]
    [InlineData("minDurationMs", "100", "null")]
    [InlineData("startDate", "\"2026-11-25T04:00:00Z\"", "null")]
    [InlineData("endDate", "\"2026-11-25T04:00:00Z\"", "null")]
    [InlineData("modee", "\"x\"", "\"y\"")]
    public async Task Wire_APropertyGivenTwice_BesideAValidOne_IsRefusedNamingIt(string name, string first, string second)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete",
            "{\"filter\":{\"typeName\":\"Contoso\",\"" + name + "\":" + first + ",\"" + name + "\":" + second + "}}");

        AssertRefusedBeforeConnecting(response, rpc, "filter." + name);
    }

    [Theory]
    [InlineData("""{"filter":{"typeName":"Contoso","typeName":null,"mode":"Async"}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","typeName":"Fabrikam"}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","typeName":"Contoso"}}""")]
    public async Task Wire_TheTypeNameGivenTwice_IsRefusedNamingIt(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        AssertRefusedBeforeConnecting(response, rpc, "filter.typeName");
    }

    // ─── A value of the wrong JSON type: the binding refuses it ──────────────────

    [Theory]
    [InlineData("""{"filter":{"typeName":5}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","messageName":true}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","primaryEntity":{}}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","startDate":20261125}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","endDate":["2026-11-25T04:00:00Z"]}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","correlationId":5}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","hasException":"yes"}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","hasException":1}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","minDurationMs":"100"}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","minDurationMs":1.5}}""")]
    [InlineData("""{"filter":{"typeName":"Contoso","minDurationMs":99999999999}}""")]
    [InlineData("""{"filter":"typeName=Contoso"}""")]
    [InlineData("""{"filter":["Contoso"]}""")]
    [InlineData("""{"filter":true}""")]
    public async Task Wire_AFilterValueOfTheWrongType_IsRefused_AndNothingIsDeleted(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        response.RootElement.TryGetProperty("result", out _).Should().BeFalse(response.RootElement.GetRawText());
        response.RootElement.GetProperty("error").GetProperty("code").GetInt32()
            .Should().Be((int)StreamJsonRpc.Protocol.JsonRpcErrorCode.InvalidParams, response.RootElement.GetRawText());
        rpc.AssertNothingReadOrDeleted();
    }

    // ─── Optional non-string values that restrict nothing alone ──────────────────

    [Theory]
    [InlineData("""{"filter":{"hasException":null}}""")]
    [InlineData("""{"filter":{"minDurationMs":null}}""")]
    [InlineData("""{"filter":{"minDurationMs":0}}""")]
    [InlineData("""{"filter":{"minDurationMs":-1}}""")]
    [InlineData("""{"filter":{"startDate":null,"endDate":null,"mode":null,"correlationId":null,"typeName":null}}""")]
    public async Task Wire_AFilterWhoseOnlyValuesAreNullOrDefaults_IsRefusedAsRestrictingNothing(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        AssertRefusedBeforeConnecting(response, rpc, "filter");
    }

    [Fact]
    public async Task Wire_ATypeNameOfOnlyWildcards_IsRefusedNamingIt()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", """{"filter":{"typeName":"%%"}}""");

        AssertRefusedBeforeConnecting(response, rpc, "filter.typeName");
    }

    [Fact]
    public async Task Wire_HasExceptionFalseAlone_DeletesOnlyTheTracesWithoutAnException()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", """{"filter":{"hasException":false}}""");

        response.RootElement.GetProperty("result").GetProperty("deletedCount").GetInt32().Should().Be(2);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.AccountCreate", "Fabrikam.Audit");
    }

    // ─── The other modes of the same method ──────────────────────────────────────

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"ids":[]}""")]
    [InlineData("""{"ids":null}""")]
    [InlineData("""{"olderThanDays":null}""")]
    public async Task Wire_NoModeAtAll_IsRefusedAsRequired(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        response.RootElement.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
            .Should().Be(ErrorCodes.Validation.RequiredField);
        rpc.AssertNothingReadOrDeleted();
    }

    [Theory]
    [InlineData("""{"olderThanDays":0}""")]
    [InlineData("""{"olderThanDays":-1}""")]
    [InlineData("""{"olderThanDays":36501}""")]
    public async Task Wire_AnAgeOutOfRange_IsRefusedBeforeConnecting(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        response.RootElement.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
            .Should().Be(ErrorCodes.Validation.InvalidValue);
        rpc.AssertNothingReadOrDeleted();
    }

    [Theory]
    [InlineData("""{"ids":[""]}""")]
    [InlineData("""{"ids":["not-a-guid"]}""")]
    [InlineData("""{"ids":["7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11","nope"]}""")]
    public async Task Wire_AnIdThatCannotBeRead_IsRefused_AndNothingIsDeleted(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        response.RootElement.GetProperty("error").GetProperty("data").GetProperty("code").GetString()
            .Should().Be(ErrorCodes.Validation.InvalidValue);
        rpc.Table.DeleteRequests.Should().Be(0);
        rpc.Table.Remaining.Should().Be(4);
    }

    [Theory]
    [InlineData("""{"ids":["x"],"filter":{"typeName":"Contoso"}}""")]
    [InlineData("""{"olderThanDays":7,"filter":{}}""")]
    public async Task Wire_TwoModes_AreRefused(string paramsJson)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", paramsJson);

        response.RootElement.TryGetProperty("result", out _).Should().BeFalse();
        rpc.AssertNothingReadOrDeleted();
    }

    // ─── A filter property the delete does not recognise ─────────────────────────

    [Theory]
    [InlineData("modee", "\"Async\"")]
    [InlineData("startDte", "\"2026-11-25T04:00:00Z\"")]
    [InlineData("startdate", "\"2026-11-25T04:00:00Z\"")]
    [InlineData("correlation_id", "\"7d5b0f7e-0d5c-4bb1-9a7e-0c7f1f9d2a11\"")]
    [InlineData("errorsOnly", "true")]
    public async Task Wire_AnUnrecognisedFilterProperty_BesideAValidOne_IsRefusedNamingIt(string name, string json)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", WithContoso(name, json));

        AssertRefusedBeforeConnecting(response, rpc, "filter." + name);
    }

    // ─── Omitted, explicit null and the controls ─────────────────────────────────

    [Fact]
    public async Task Wire_OmittedTypedCriteria_StayAbsent_TheValidTextFilterDeletesOnlyItsMatches()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", """{"filter":{"typeName":"Contoso.Plugins.AccountCreate"}}""");

        response.RootElement.GetProperty("result").GetProperty("deletedCount").GetInt32().Should().Be(1);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.AccountCreate");
    }

    /// <summary>
    /// The current policy, pinned and not changed: an explicit JSON <c>null</c> for an optional filter
    /// property binds to the same value as omitting it (no shipped client sends one; see the PR).
    /// </summary>
    [Theory]
    [InlineData("mode")]
    [InlineData("startDate")]
    [InlineData("endDate")]
    [InlineData("correlationId")]
    [InlineData("messageName")]
    public async Task Wire_AnExplicitNullTypedCriterion_IsTreatedAsOmitted_CurrentPolicy(string field)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", WithContoso(field, "null"));

        response.RootElement.GetProperty("result").GetProperty("deletedCount").GetInt32().Should().Be(1);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.AccountCreate");
    }

    [Fact]
    public async Task Wire_AnExplicitNullFilterAlone_IsRefusedAsNoMode_CurrentPolicy()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", """{"filter":null}""");

        var error = response.RootElement.GetProperty("error");
        error.GetProperty("data").GetProperty("code").GetString().Should().Be(ErrorCodes.Validation.RequiredField);
        rpc.AssertNothingReadOrDeleted();
    }

    [Fact]
    public async Task Wire_AnEmptyFilter_IsRefusedAsRestrictingNothing()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", """{"filter":{}}""");

        AssertRefusedBeforeConnecting(response, rpc, "filter");
    }

    [Fact]
    public async Task Wire_BlankTextAlone_IsRefusedNamingTheFirstBlankField()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete",
            """{"filter":{"typeName":"","messageName":"  ","primaryEntity":"\t"}}""");

        AssertRefusedBeforeConnecting(response, rpc, "filter.typeName");
    }

    [Fact]
    public async Task Wire_AValidTypedCriterion_StillDeletesOnlyItsMatches()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete",
            """{"filter":{"typeName":"Contoso.Plugins.ContactUpdate","mode":"Async","startDate":"2026-11-25T09:30:00+05:30"}}""");

        response.RootElement.GetProperty("result").GetProperty("deletedCount").GetInt32().Should().Be(1);
        rpc.DeletedTypeNames().Should().BeEquivalentTo("Contoso.Plugins.ContactUpdate");
    }

    // ─── pluginTraces/list ───────────────────────────────────────────────────────

    /// <summary>The list used to leave such a value out, so it held traces that were not asked for (#1947).</summary>
    [Theory]
    [InlineData("mode", "\"\"")]
    [InlineData("mode", "\" \"")]
    [InlineData("mode", "\"Sideways\"")]
    [InlineData("mode", "\"0\"")]
    [InlineData("mode", "\"Synchronous,Asynchronous\"")]
    [InlineData("startDate", "\"\"")]
    [InlineData("startDate", "\"garbage\"")]
    [InlineData("startDate", "\"2026-11-25\"")]
    [InlineData("endDate", "\" \"")]
    [InlineData("endDate", "\"2026-13-45T10:00:00Z\"")]
    public async Task Wire_List_AModeOrDateThatCannotBeRead_IsRefusedBeforeConnecting(string field, string json)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/list", WithContoso(field, json));

        AssertRefusedBeforeConnecting(response, rpc, "filter." + field);
        response.RootElement.GetProperty("error").GetProperty("message").GetString()
            .Should().Contain("filter." + field).And.Contain("nothing was listed").And.NotContain("deleted");
    }

    /// <summary>The panel sends <c>Async</c> and <c>Sync</c>, which the list did not know and ignored.</summary>
    [Theory]
    [InlineData("\"mode\":\"Async\"", "Contoso.Plugins.ContactUpdate", "Fabrikam.Sync")]
    [InlineData("\"mode\":\"sync\"", "Contoso.Plugins.AccountCreate", "Fabrikam.Audit")]
    [InlineData("\"mode\":\"Synchronous\"", "Contoso.Plugins.AccountCreate", "Fabrikam.Audit")]
    [InlineData("\"startDate\":\"2026-11-25T04:00:00.000Z\"", "Contoso.Plugins.ContactUpdate", "Fabrikam.Audit")]
    [InlineData("\"endDate\":\"2026-11-25T09:30:00+05:30\"", "Contoso.Plugins.AccountCreate", "Fabrikam.Sync")]
    [InlineData("\"mode\":null,\"startDate\":null,\"typeName\":\"Contoso\"", "Contoso.Plugins.AccountCreate", "Contoso.Plugins.ContactUpdate")]
    public async Task Wire_List_AModeOrDateThatCanBeRead_ListsOnlyTheMatchingTraces(string properties, params string[] listed)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/list", "{\"filter\":{" + properties + "}}");

        response.RootElement.GetProperty("result").GetProperty("traces").EnumerateArray()
            .Select(t => t.GetProperty("typeName").GetString()).Should().BeEquivalentTo(listed);
    }

    [Theory]
    [InlineData("\"typeNameContains\":\"plugins.\"", "Contoso.Plugins.AccountCreate", "Contoso.Plugins.ContactUpdate")]
    [InlineData("\"typeNameContains\":\"Contoso%Create\"")]
    [InlineData("\"typeName\":\"Contoso.Plugins.AccountCreate\",\"exactNames\":true", "Contoso.Plugins.AccountCreate")]
    [InlineData("\"typeName\":\"Contoso\",\"exactNames\":true")]
    public async Task Wire_List_MatchesPartOfTheNameOrWholeNamesAsAsked(string properties, params string[] listed)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/list", "{\"filter\":{" + properties + "}}");

        response.RootElement.GetProperty("result").GetProperty("traces").EnumerateArray()
            .Select(t => t.GetProperty("typeName").GetString()).Should().BeEquivalentTo(listed);
    }

    [Fact]
    public async Task Wire_List_GivesTheStageOfTheStepsThatExist()
    {
        Guid known = Guid.NewGuid(), gone = Guid.NewGuid();
        using var rpc = await RpcFixture.CreateAsync(
            new FakeTraceRow("A", PluginTraceDeleteFilterGuardTests.Now, StepId: known),
            new FakeTraceRow("B", PluginTraceDeleteFilterGuardTests.Now, StepId: gone),
            new FakeTraceRow("C", PluginTraceDeleteFilterGuardTests.Now));
        rpc.Table.StepStages[known] = 10;

        var result = (await SendAsync(rpc.Handler, "pluginTraces/list", "{}")).RootElement.GetProperty("result");

        result.GetProperty("stepsRead").GetBoolean().Should().BeTrue();
        result.GetProperty("totalIsUnknown").GetBoolean().Should().BeFalse();
        result.GetProperty("traces").EnumerateArray().ToDictionary(
                t => t.GetProperty("typeName").GetString()!,
                t => t.TryGetProperty("stepStage", out var stage) ? stage.GetInt32() : (int?)null)
            .Should().BeEquivalentTo(new Dictionary<string, int?> { ["A"] = 10, ["B"] = null, ["C"] = null });
    }

    /// <summary>A delete matches names whole, so it refuses the list's looser condition and does not drop it.</summary>
    [Theory]
    [InlineData("typeNameContains", "\"Contoso\"")]
    [InlineData("exactNames", "false")]
    public async Task Wire_Delete_RefusesTheConditionsOfAList(string field, string json)
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/delete", WithContoso(field, json));

        AssertRefusedBeforeConnecting(response, rpc, "filter." + field);
    }

    [Fact]
    public async Task Wire_List_StillIgnoresUnrecognisedPropertiesAndEmptyNames()
    {
        using var rpc = await RpcFixture.CreateAsync();

        var response = await SendAsync(rpc.Handler, "pluginTraces/list",
            """{"filter":{"typeName":"Contoso","modee":"x","messageName":"","primaryEntity":""}}""");

        var traces = response.RootElement.GetProperty("result").GetProperty("traces");
        traces.EnumerateArray().Select(t => t.GetProperty("typeName").GetString())
            .Should().BeEquivalentTo("Contoso.Plugins.AccountCreate", "Contoso.Plugins.ContactUpdate");
        rpc.Table.DeleteRequests.Should().Be(0);
        rpc.Table.Remaining.Should().Be(4);
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>The params of a delete whose filter is a valid type name and one more property, as JSON text.</summary>
    private static string WithContoso(string name, string jsonValue)
        => "{\"filter\":{\"typeName\":\"Contoso.Plugins.AccountCreate\",\"" + name + "\":" + jsonValue + "}}";

    private static void AssertRefusedBeforeConnecting(
        JsonDocument response, RpcFixture rpc, string field, bool allowBindingError = false)
    {
        response.RootElement.TryGetProperty("result", out _).Should().BeFalse(response.RootElement.GetRawText());
        var error = response.RootElement.GetProperty("error");
        var hasValidationErrors = error.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("validationErrors", out _);
        if (allowBindingError && !hasValidationErrors)
        {
            // A JSON value of the wrong type never reaches the handler: the binding refuses it.
            error.GetProperty("code").GetInt32().Should().Be((int)StreamJsonRpc.Protocol.JsonRpcErrorCode.InvalidParams, error.GetRawText());
        }
        else
        {
            data.GetProperty("code").GetString().Should().Be(ErrorCodes.Validation.InvalidValue, error.GetRawText());
            data.GetProperty("validationErrors").EnumerateArray().Select(e => e.GetProperty("field").GetString())
                .Should().ContainSingle().Which.Should().Be(field);
        }

        rpc.AssertNothingReadOrDeleted();
    }

    // One JSON-RPC request, written as text and framed as the daemon frames it, through the daemon's own
    // formatter and method binding; returns the parsed response.
    private static async Task<JsonDocument> SendAsync(RpcMethodHandler handler, string method, string paramsJson)
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var client = clientStream;
        using var server = serverStream;
        using var jsonRpc = new JsonRpc(new HeaderDelimitedMessageHandler(server, server, new SystemTextJsonFormatter()));
        jsonRpc.AddLocalRpcTarget(handler);
        jsonRpc.StartListening();
        var payload = Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{paramsJson}}}""");

        var body = await HangBackstop.WaitAsync(async token =>
        {
            await client.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n"), token);
            await client.WriteAsync(payload, token);
            await client.FlushAsync(token);

            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                await client.ReadExactlyAsync(one, token);
                header.Append((char)one[0]);
                Assert.True(header.Length < 4096);
            }
            var lengthLine = header.ToString().Split("\r\n")
                .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            var length = int.Parse(lengthLine.Split(':')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(length, 1, 65536);
            var response = new byte[length];
            await client.ReadExactlyAsync(response, token);
            return response;
        }, $"the JSON-RPC response to '{method}'");

        return JsonDocument.Parse(body);
    }
}
