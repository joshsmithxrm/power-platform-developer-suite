using System.Text.Json;
using PPDS.Cli.Commands;
using PPDS.Cli.Commands.Data;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Migration.Import;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Data;

/// <summary>The JSON output of <c>data import</c> and <c>data copy</c> gives each warning's code (#2605).</summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class WarningCodeOutputTests
{
    [Fact]
    public void Write_Json_GivesTheCodeOfEachWarning()
    {
        var previous = Console.Out;
        using var stdout = new StringWriter();
        Console.SetOut(stdout);
        try
        {
            new ImportOutcome(OutputFormat.Json, debug: false)
            {
                Result = new ImportResult
                {
                    Success = true,
                    Warnings = [new ImportWarning { Code = ImportWarningCodes.BulkNotSupported, Entity = "team", Message = "No bulk requests" }]
                }
            }.Write();
        }
        finally
        {
            Console.SetOut(previous);
        }

        using var output = JsonDocument.Parse(stdout.ToString());
        var warning = Assert.Single(output.RootElement.GetProperty("data").GetProperty("warnings").EnumerateArray());
        Assert.Equal(ImportWarningCodes.BulkNotSupported, warning.GetProperty("code").GetString());
        Assert.Equal("team", warning.GetProperty("entity").GetString());
    }
}
