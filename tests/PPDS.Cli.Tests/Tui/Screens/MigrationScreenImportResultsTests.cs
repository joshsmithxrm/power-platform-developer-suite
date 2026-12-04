using PPDS.Cli.Tui.Screens;
using PPDS.Migration.Import;
using Xunit;

namespace PPDS.Cli.Tests.Tui.Screens;

/// <summary>
/// The TUI's import results show the records and deferred lookup updates that got no answer from Dataverse (#1944),
/// so an entity is not shown as written when part of it may not have been.
/// </summary>
[Trait("Category", "TuiUnit")]
public class MigrationScreenImportResultsTests
{
    [Fact]
    public void FormatImportResults_ShowsTheNoAnswerRecords()
    {
        var result = new ImportResult
        {
            Success = false,
            SourceRecordCount = 305,
            RecordsImported = 205,
            RecordsNotAttempted = 100,
            DeferredUpdatesNotAttempted = 3,
            EntityResults = new[]
            {
                new EntityImportResult
                {
                    EntityLogicalName = "account",
                    TierNumber = 0,
                    RecordCount = 305,
                    SuccessCount = 205,
                    NotAttemptedCount = 100,
                    Success = false
                }
            }
        };

        var text = MigrationScreen.FormatImportResults(result);

        Assert.Contains("No answer: 100 record(s) got no answer from Dataverse; they may or may not have been written", text);
        Assert.Contains("No answer: 3 deferred lookup update(s) got no answer from Dataverse; they may or may not have been applied", text);
        Assert.Contains("account (tier 0): 205/305, 100 no answer [FAIL]", text);
    }

    [Fact]
    public void FormatImportResults_EveryRecordAnswered_HasNoNoAnswerLine()
    {
        var result = new ImportResult
        {
            Success = true,
            SourceRecordCount = 2,
            RecordsImported = 2,
            EntityResults = new[]
            {
                new EntityImportResult { EntityLogicalName = "account", RecordCount = 2, SuccessCount = 2 }
            }
        };

        var text = MigrationScreen.FormatImportResults(result);

        Assert.DoesNotContain("No answer", text);
        Assert.DoesNotContain("no answer", text);
        Assert.Contains("account (tier 0): 2/2 [OK]", text);
    }
}
