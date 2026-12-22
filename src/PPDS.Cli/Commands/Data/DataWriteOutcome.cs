using System.CommandLine;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// What the data commands that write (<c>load</c>, <c>update</c>, <c>delete</c>, <c>truncate</c>, <c>import</c> and
/// <c>copy</c>) share: they stop at the first error unless <c>--continue-on-error</c> is given, and the same outcome
/// gives the same exit code (#1708).
/// </summary>
internal static class DataWriteOutcome
{
    /// <summary>Creates the <c>--continue-on-error</c> option, off by default.</summary>
    internal static Option<bool> CreateContinueOnErrorOption() => new("--continue-on-error")
    {
        Description = "Go on with the other records when a record fails. By default the command stops at the first error",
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

    /// <summary>Says on stderr why records were not attempted after a failure, and how to go on past one.</summary>
    internal static void WriteStoppedAtError(bool continueOnError, bool cancelled, int failed, int notAttempted)
    {
        if (continueOnError || cancelled || failed == 0 || notAttempted == 0)
        {
            return;
        }

        Console.Error.WriteLine();
        Console.Error.WriteLine("Stopped at the first error. Use --continue-on-error to go on with the other records.");
    }
}
