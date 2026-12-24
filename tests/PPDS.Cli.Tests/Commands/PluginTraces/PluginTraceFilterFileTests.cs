using System.Text.Json;
using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.PluginTraces;

/// <summary>The filter file of <c>plugin-traces list</c> (#2524).</summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class PluginTraceFilterFileTests
{
    [Theory]
    [InlineData("\"Sync\"", PluginTraceMode.Synchronous)]
    [InlineData("\"synchronous\"", PluginTraceMode.Synchronous)]
    [InlineData("\"ASYNC\"", PluginTraceMode.Asynchronous)]
    [InlineData("0", PluginTraceMode.Synchronous)]
    [InlineData("1", PluginTraceMode.Asynchronous)]
    [InlineData("null", null)]
    public void Mode_TakesTheNamesOfTheOption_AndTheNumbers(string value, PluginTraceMode? expected)
        => Assert.Equal(expected, PluginTraceFilterFile.Parse($$"""{ "mode": {{value}} }""")!.Mode);

    [Theory]
    [InlineData("\"plugin\"", PluginTraceOperationType.Plugin)]
    [InlineData("\"WorkflowActivity\"", PluginTraceOperationType.WorkflowActivity)]
    [InlineData("\"Unknown\"", PluginTraceOperationType.Unknown)]
    [InlineData("2", PluginTraceOperationType.WorkflowActivity)]
    public void OperationType_TakesNamesAndNumbers(string value, PluginTraceOperationType expected)
        => Assert.Equal(expected, PluginTraceFilterFile.Parse($$"""{ "operationType": {{value}} }""")!.OperationType);

    [Fact]
    public void EveryPropertyOfTheFilter_IsRead_InAnyLetterCase()
    {
        var filter = PluginTraceFilterFile.Parse("""
            { "typeName": "T", "MessageName": "Create", "PRIMARYENTITY": "account", "mode": "sync", "operationType": "Plugin",
              "minDepth": 1, "maxDepth": 2, "createdAfter": "2026-01-01T00:00:00Z", "createdBefore": "2026-02-01T00:00:00Z",
              "minDurationMs": 3, "maxDurationMs": 4, "hasException": true, "orderBy": "createdon",
              "correlationId": "00000000-0000-0000-0000-000000000001", "requestId": "00000000-0000-0000-0000-000000000002",
              "pluginStepId": "00000000-0000-0000-0000-000000000003" }
            """)!;

        Assert.All(typeof(PluginTraceFilter).GetProperties(), property => Assert.NotNull(property.GetValue(filter)));
        Assert.Equal("account", filter.PrimaryEntity);
    }

    [Theory]
    [InlineData("""{ "modee": "Sync" }""", "modee")]
    [InlineData("""{ "typeName": "T", "errorsOnly": true }""", "errorsOnly")]
    [InlineData("""{ "mode": 7 }""", "mode")]
    [InlineData("""{ "mode": "0" }""", "mode")]
    [InlineData("""{ "mode": "Synchron" }""", "mode")]
    [InlineData("""{ "mode": true }""", "mode")]
    [InlineData("""{ "operationType": 3 }""", "operationType")]
    [InlineData("""{ "operationType": "Plug-in" }""", "operationType")]
    public async Task WhatTheFilterDoesNotKnow_IsRefusedByNameBeforeConnecting(string content, string property)
    {
        var file = Path.GetTempFileName();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit;
        try
        {
            await File.WriteAllTextAsync(file, content);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            exit = await Program.InvokeAsync(Program.Parse(Program.CreateRootCommand(false),
                ["plugin-traces", "list", "--filter", file, "--output-format", "json"]));
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            File.Delete(file);
        }

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        using var document = JsonDocument.Parse(stdout.ToString().Length > 0 ? stdout.ToString() : stderr.ToString());
        var error = document.RootElement.GetProperty("error");
        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.GetProperty("code").GetString());
        Assert.Contains($"'{property}'", error.GetProperty("message").GetString());
    }
}
