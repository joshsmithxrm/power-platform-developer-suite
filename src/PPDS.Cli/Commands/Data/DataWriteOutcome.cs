using System.CommandLine;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.BulkOperations;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// What the data commands that write (<c>load</c>, <c>update</c>, <c>delete</c>, <c>truncate</c>, <c>import</c> and
/// <c>copy</c>) share: they stop at the first error unless <c>--continue-on-error</c> is given, and the same outcome
/// gives the same exit code (#1708).
/// </summary>
internal static class DataWriteOutcome
{
    /// <summary>Creates the <c>--continue-on-error</c> option, off by default.</summary>
    /// <param name="severalTables">Whether the command writes several tables, which all stop at the first error (#2403).</param>
    internal static Option<bool> CreateContinueOnErrorOption(bool severalTables = false) => new("--continue-on-error")
    {
        Description = "Go on with the other records when a record fails. By default the command stops at the first error"
            + (severalTables ? ": no further rows are sent to any table, and requests already sent finish" : ""),
        DefaultValueFactory = _ => false
    };

    /// <summary>
    /// The exit code of a run that returned its counts: 0 when every record was written, 2 when it was cancelled, 12
    /// when Dataverse did not answer for a write (check the target before retrying), and 1 when records failed.
    /// </summary>
    internal static int ToExitCode(bool success, bool cancelled, int unconfirmed) =>
        cancelled ? ExitCodes.Failure
        : unconfirmed > 0 ? ExitCodes.Incomplete
        : success ? ExitCodes.Success
        : ExitCodes.PartialSuccess;

    /// <summary>
    /// Says on stderr that Dataverse gave one error for a whole batch, so that a valid record is not taken for the cause,
    /// and how to find the record that is. A record is named only when the error contains its ID or that of its lookup.
    /// </summary>
    /// <param name="errors">Every error of the run, with the name the output uses for its record, such as "row 3".</param>
    /// <param name="continueOnError">Whether <c>--continue-on-error</c> was given.</param>
    /// <param name="hasBatchSize">Whether the command has <c>--batch-size</c>.</param>
    internal static void WriteRefusedBatches(
        IEnumerable<(RefusedBatch? Batch, string Record)> errors, bool continueOnError, bool hasBatchSize = true)
    {
        const int shown = 5;
        var refused = errors.Where(error => error.Batch is not null).ToList();
        if (refused.Count == 0)
        {
            return;
        }

        var written = refused.All(error => error.Batch!.NothingWritten)
            ? "Nothing in such a batch was written."
            : "A part of such a batch may have been written, so check the target before you retry.";
        Console.Error.WriteLine();
        Console.Error.WriteLine(
            $"{refused.Count:N0} of these records were in a batch that Dataverse refused as a whole. It gave one error for all records " +
            $"of the batch, so valid records are listed with it too. {written}");

        var named = refused.Where(error => error.Batch!.HasIdInError).Select(error => error.Record).ToList();
        if (named.Count > 0)
        {
            var more = named.Count > shown ? $" and {named.Count - shown:N0} more" : "";
            Console.Error.WriteLine($"The error contains an ID that is in {string.Join(", ", named.Take(shown))}{more}.");
        }

        string[] ways =
        [
            .. !continueOnError ? ["--continue-on-error, which sends the records of a refused batch one at a time if the table is a standard one"] : Array.Empty<string>(),
            .. hasBatchSize ? ["a smaller --batch-size"] : Array.Empty<string>()
        ];
        if (ways.Length > 0)
        {
            Console.Error.WriteLine($"To find the record that is wrong, use {string.Join(", or ", ways)}.");
        }
    }

    /// <summary>Says on stderr why records were not attempted after a failure, and how to go on past one.</summary>
    internal static void WriteStoppedAtError(bool continueOnError, bool cancelled, int failed, int unconfirmed, int notAttempted)
    {
        if (continueOnError || cancelled || failed + unconfirmed == 0 || notAttempted == 0)
        {
            return;
        }

        Console.Error.WriteLine();
        Console.Error.WriteLine((failed > 0 ? "Stopped at the first error." : "Stopped because Dataverse did not answer for a write.") +
            " Use --continue-on-error to go on with the other records.");
    }
}
