using System.CommandLine;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Services.Data;
using PPDS.Cli.Services.Environment;

namespace PPDS.Cli.Commands.Data;

/// <summary>What <c>data update</c> and <c>data delete</c> share to preview a change and to make only the reviewed one.</summary>
internal static class ReviewedChange
{
    private const int MaxShownText = 100;
    private const int MaxShownRecords = 20;

    /// <summary>Creates <c>--reviewed</c>.</summary>
    /// <param name="verb">What the command does: update or delete.</param>
    internal static Option<string?> CreateOption(string verb)
    {
        // An update compares the current values too. A delete has no values to compare.
        var keptElsewhere = verb == "delete" ? " This includes values that Dataverse keeps in another table, such as the address of an account." : "";
        var option = new Option<string?>("--reviewed")
        {
            Description = $"The review code that --dry-run gave: {verb}s without a prompt, but only if it is the change of that preview and none of its records was written or deleted since; otherwise nothing is {verb}d, and the changed records are named when it can be told which they are. A change in a related table is not noticed: if the records were selected by one, run that query again first.{keptElsewhere} Nor is a record written in the moment between this check and the {verb}. --bypass-plugins and --bypass-flows are not part of the code. The code confirms the environment too, so --confirm-env is not needed"
        };
        option.Validators.Add(result =>
        {
            if (string.IsNullOrWhiteSpace(result.GetValue(option)))
            {
                result.AddError("--reviewed needs the review code of a --dry-run.");
            }
        });
        return option;
    }

    /// <summary>
    /// The address that counts as confirmed. The review code is only valid for the environment of its preview, and the
    /// preview showed that environment next to the code, so <c>--reviewed</c> confirms it (#1015). An address given with
    /// <c>--confirm-env</c> is still compared.
    /// </summary>
    internal static string? ConfirmedEnvironment(IServiceProvider services, GlobalOptionValues options, string? reviewed) =>
        options.ConfirmEnvironment ??
        (reviewed == null ? null : services.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl);

    /// <summary>Writes the environment and the review code of a dry run, or why there is no code.</summary>
    internal static void WriteCode(DataChangePreview preview, PreviewedEnvironment environment, int shown)
    {
        environment.Write(hasReviewCode: preview.ReviewCode != null);
        if (preview.ReviewCode != null)
        {
            if (shown < preview.Records.Count)
            {
                Console.Error.WriteLine($"{preview.Records.Count - shown} more record(s) are not shown above; the review code covers them too. To see them all, use -f json.");
            }

            Console.Error.WriteLine($"Review code: {preview.ReviewCode}");
            Console.Error.WriteLine("To make exactly this change, run the command again with --reviewed and this code instead of --dry-run.");
        }
        else
        {
            WriteMissingCode(preview);
        }
    }

    /// <summary>Says why there is no review code, if there is none.</summary>
    internal static void WriteMissingCode(DataChangePreview preview)
    {
        if (preview.NoReviewCodeReason != null)
        {
            Console.Error.WriteLine($"No review code: {preview.NoReviewCodeReason}");
        }
    }

    /// <summary>Reports the refusal with every record that differs, and returns the exit code.</summary>
    internal static int WriteRefusal(RecordsChangedException ex, bool json, bool debug)
    {
        var error = ExceptionMapper.Map(ex, debug: debug);
        if (json)
        {
            new JsonOutputWriter(debugMode: debug).WriteResult(new CommandResult<object>
            {
                Data = new { changedRecords = ex.Records.Select(r => new { recordId = r.Id, r.Name, r.Found }) },
                Error = error
            });
            return ExceptionMapper.ToExitCode(ex);
        }

        Console.Error.WriteLine($"Error: {error.Message}");
        foreach (var record in ex.Records.Take(MaxShownRecords))
        {
            Console.Error.WriteLine($"  {RecordLine(record.Id, record.Name)}{(record.Found ? "" : ": no longer there")}");
        }

        if (ex.Records.Count > MaxShownRecords)
        {
            Console.Error.WriteLine($"  ... and {ex.Records.Count - MaxShownRecords} more");
        }

        return ExceptionMapper.ToExitCode(ex);
    }

    /// <summary>A record by its name, if it has one, and its id.</summary>
    internal static string RecordLine(Guid id, string? name) => string.IsNullOrEmpty(name) ? $"{id}" : $"{Shorten(name)} ({id})";

    /// <summary>A value for a person to read. A lookup to several tables is written as <c>--set</c> takes it: <c>account:GUID</c>.</summary>
    internal static string Describe(UpdatePreviewValue value, int start = 0) => value switch
    {
        { IsNotShown: true } => "(a value that cannot be shown here)",
        { Value: null } => "(empty)",
        { IsText: true } => $"\"{Shorten(value.Value, start)}\"",
        { Label: { Length: > 0 } label } => $"{Shorten(label)} ({ValueWithTable(value)})",
        _ => ValueWithTable(value)
    };

    private static string ValueWithTable(UpdatePreviewValue value) => value.Table == null ? value.Value! : $"{value.Table}:{value.Value}";

    /// <summary>One line of at most 100 characters from <paramref name="start"/>: a stored text can hold line breaks, and characters that change what a terminal shows.</summary>
    internal static string Shorten(string text, int start = 0)
    {
        var line = string.Concat(text.Skip(start).Take(MaxShownText).Select(c => c switch
        {
            '\r' => "\\r",
            '\n' => "\\n",
            '\t' => "\\t",
            _ when char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format => $"\\u{(int)c:X4}",
            _ => c.ToString()
        }));
        if (start > 0) line = "..." + line;
        if (text.Length > start + MaxShownText) line += "...";
        return text.Length > MaxShownText ? $"{line} ({text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters)" : line;
    }
}
