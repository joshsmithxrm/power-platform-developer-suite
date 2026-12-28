using System.Text.Json;
using PPDS.Cli.Commands;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.PluginTraces;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.PluginTraces;

/// <summary>The filter file of <c>plugin-traces list</c> (#2524).</summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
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
        => Assert.Equal(expected, PluginTraceFilterFile.Parse($$"""{ "mode": {{value}} }""").Filter!.Mode);

    [Theory]
    [InlineData("\"plugin\"", PluginTraceOperationType.Plugin)]
    [InlineData("\"WorkflowActivity\"", PluginTraceOperationType.WorkflowActivity)]
    [InlineData("\"Unknown\"", PluginTraceOperationType.Unknown)]
    [InlineData("2", PluginTraceOperationType.WorkflowActivity)]
    public void OperationType_TakesNamesAndNumbers(string value, PluginTraceOperationType expected)
        => Assert.Equal(expected, PluginTraceFilterFile.Parse($$"""{ "operationType": {{value}} }""").Filter!.OperationType);

    [Fact]
    public void EveryPropertyOfTheFilter_IsRead_InAnyLetterCase()
    {
        var (filter, warnings) = PluginTraceFilterFile.Parse("""
            { "typeName": "T", "typeNameContains": "t", "exactNames": true, "MessageName": "Create", "PRIMARYENTITY": "account", "mode": "sync", "operationType": "Plugin",
              "minDepth": 1, "maxDepth": 2, "createdAfter": "2026-01-01T00:00:00Z", "createdBefore": "2026-02-01T00:00:00Z",
              "minDurationMs": 3, "maxDurationMs": 4, "hasException": true, "orderBy": "createdon",
              "correlationId": "00000000-0000-0000-0000-000000000001", "requestId": "00000000-0000-0000-0000-000000000002",
              "pluginStepId": "00000000-0000-0000-0000-000000000003" }
            """);

        Assert.Empty(warnings);
        Assert.All(typeof(PluginTraceFilter).GetProperties(), property => Assert.NotNull(property.GetValue(filter)));
        Assert.Equal("account", filter!.PrimaryEntity);
    }

    [Theory]
    [InlineData("""{ "modee": "Sync" }""", "'modee'")]
    [InlineData("""{ "typeName": "T", "$schema": "x", "_comment": "y" }""", "'$schema', '_comment'")]
    [InlineData("""{ "mode": 7 }""", "'mode' is 7")]
    [InlineData("""{ "operationType": 3 }""", "'operationType' is 3")]
    public async Task WhatTheFilterDoesNotKnow_IsNamedInAWarning_AndTheCommandGoesOn(string content, string named)
    {
        Assert.Contains(named, Assert.Single(PluginTraceFilterFile.Parse(content).Warnings));

        var (exit, stdout, stderr) = await ListAsync(content);

        // There is no profile here, so going on ends at the sign-in.
        Assert.Equal(ExitCodes.AuthError, exit);
        Assert.Contains("Warning: ", stderr);
        Assert.Contains(named, stderr);
        Assert.DoesNotContain("Warning", stdout);
    }

    [Theory]
    [InlineData("""{ "mode": "0" }""", "mode")]
    [InlineData("""{ "mode": "Synchron" }""", "mode")]
    [InlineData("""{ "mode": true }""", "mode")]
    [InlineData("""{ "operationType": "Plug-in" }""", "operationType")]
    public async Task AValueThatNamesNone_IsRefusedBeforeConnecting(string content, string property)
    {
        var (exit, stdout, stderr) = await ListAsync(content);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        using var document = JsonDocument.Parse(stdout.Length > 0 ? stdout : stderr);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.GetProperty("code").GetString());
        Assert.Contains($"'{property}'", error.GetProperty("message").GetString());
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> ListAsync(string content)
    {
        var file = Path.GetTempFileName();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var previousConfig = Environment.GetEnvironmentVariable("PPDS_CONFIG_DIR");
        var config = Directory.CreateTempSubdirectory("ppds-filter-file-");
        try
        {
            await File.WriteAllTextAsync(file, content);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", config.FullName);
            var exit = await Program.InvokeAsync(Program.Parse(Program.CreateRootCommand(false),
                ["plugin-traces", "list", "--filter", file, "--output-format", "json"]));
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", previousConfig);
            File.Delete(file);
            config.Delete(recursive: true);
        }
    }
}
