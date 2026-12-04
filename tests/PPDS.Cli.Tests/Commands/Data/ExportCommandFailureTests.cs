using System.Text.Json;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tui.Screens;
using PPDS.Migration.Export;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>
/// A failed <c>data export</c> says that no file was written and names each table that failed and why (#2087).
/// </summary>
public sealed class ExportCommandFailureTests
{
    private const string OutputPath = "/exports/n1.zip";

    private static ExportResult FailedResult() => new()
    {
        Success = false,
        EntityResults = new[]
        {
            new EntityExportResult { EntityLogicalName = "account", Success = false, ErrorMessage = "account.revenue refused" },
            new EntityExportResult { EntityLogicalName = "contact", Success = true, RecordCount = 2 }
        },
        Errors = new[]
        {
            new MigrationError { Phase = MigrationPhase.Exporting, EntityLogicalName = "contact", Message = "M2M relationship 'contactleads' export failed: denied" },
            new MigrationError { Phase = MigrationPhase.Exporting, EntityLogicalName = "account", Message = "account.revenue refused" }
        }
    };

    [Fact]
    public void FailureIsCodedAndNamesEachTable()
    {
        var failure = ExportCommand.BuildFailure(FailedResult(), OutputPath);

        Assert.False(failure.Success);
        Assert.Equal(ErrorCodes.Data.ExportFailed, failure.Error!.Code);
        Assert.Contains("no file was written to " + OutputPath, failure.Error.Message);
        Assert.Contains("2 table(s) could not be read completely: account, contact.", failure.Error.Message);
        Assert.Equal(new[] { "account", "contact" }, failure.Results!.Select(r => r.Name));
        Assert.All(failure.Results!, r => Assert.Equal(ErrorCodes.Data.ExportFailed, r.Error!.Code));
        Assert.Equal("account.revenue refused", failure.Results![0].Error!.Message);
    }

    [Fact]
    public void ErrorsWithoutATableAreReportedAsTheExport()
    {
        var result = new ExportResult
        {
            Success = false,
            Errors = new[] { new MigrationError { Phase = MigrationPhase.Exporting, Message = "disk full" } }
        };

        var failure = ExportCommand.BuildFailure(result, OutputPath);

        Assert.EndsWith("left unchanged. disk full", failure.Error!.Message);
        Assert.Equal(ExportCommand.NoTableItemName, Assert.Single(failure.Results!).Name);
    }

    [Fact]
    public void JsonOutputCarriesTheCodeAndEachTableOnStdout()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        ExportCommand.WriteFailure(ExportCommand.BuildFailure(FailedResult(), OutputPath), OutputFormat.Json, stdout, stderr);

        Assert.Equal(string.Empty, stderr.ToString());
        using var json = JsonDocument.Parse(stdout.ToString());
        var root = json.RootElement;
        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Equal("Data.ExportFailed", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(OutputPath, root.GetProperty("error").GetProperty("target").GetString());
        var results = root.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(new[] { "account", "contact" }, results.Select(r => r.GetProperty("name").GetString()));
        Assert.Equal("account.revenue refused", results[0].GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void TextOutputNamesEachTableAndWhyOnStderr()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        ExportCommand.WriteFailure(ExportCommand.BuildFailure(FailedResult(), OutputPath), OutputFormat.Text, stdout, stderr);

        Assert.Equal(string.Empty, stdout.ToString());
        var text = stderr.ToString();
        Assert.StartsWith("Error: Export failed; no file was written to " + OutputPath, text);
        Assert.Contains("  account: account.revenue refused", text);
        Assert.Contains("  contact: M2M relationship 'contactleads' export failed: denied", text);
    }

    [Fact]
    [Trait("Category", "TuiUnit")]
    public void MigrationScreenSaysNoFileWasWritten()
    {
        var text = MigrationScreen.FormatExportResults(FailedResult());

        Assert.StartsWith("Export failed: no file was written", text);
        Assert.Contains("account: account.revenue refused", text);
    }
}
