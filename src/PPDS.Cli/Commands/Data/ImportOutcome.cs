using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Security;
using PPDS.Migration.Export;
using PPDS.Migration.Import;
using PPDS.Migration.Progress;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// The one result that <c>data import</c> and <c>data copy</c> write at the end, for a success and for every failure
/// after the import began: what was written, which records were not and why, and the error, whose code decides the exit
/// code (#2507). The progress lines on stderr stay as they are.
/// </summary>
internal sealed class ImportOutcome(OutputFormat outputFormat, bool debug)
{
    /// <summary>The most errors, and the most warnings, the JSON output lists. It says how many are left out.</summary>
    internal const int MaxListed = 100;

    /// <summary>What the source environment gave; only a copy has it.</summary>
    public ExportResult? Exported { get; set; }

    /// <summary>What the importer returned or reported, or null when it did neither.</summary>
    public ImportResult? Result { get; set; }

    /// <summary>What stopped the importer, or null when it went to the end.</summary>
    public Exception? Stop { get; set; }

    /// <summary>The files of <c>--error-report</c> that this import wrote.</summary>
    public ImportReportFiles? ErrorReport { get; set; }

    /// <summary>
    /// The code for an import that returned its result, or null when everything was written. A write without an answer
    /// comes first, because the target has to be checked. A lost connection or sign-in comes before failed records,
    /// because it is not about a record.
    /// </summary>
    /// <param name="result">What the importer returned.</param>
    /// <param name="stop">What stopped the importer, if something did.</param>
    internal static string? CodeOf(ImportResult result, Exception? stop)
    {
        if (HasUnconfirmed(result))
            return ErrorCodes.Data.WriteUnconfirmed;

        if (result.Success)
            return null;

        var stopCode = stop is null ? null : CodeOf(stop);
        if (stopCode is not null && ErrorExitCodes.Of(stopCode) is ExitCodes.ConnectionError or ExitCodes.AuthError or ExitCodes.Incomplete)
            return stopCode;

        var linksLeftOut = result.Warnings.Any(w => w.Code is ImportWarningCodes.ReferencesNotSent or ImportWarningCodes.RoleMappingSkipped);
        if (linksLeftOut || result.RecordsIncomplete > 0 || result.RelationshipsFailed > 0 || result.UnresolvedLookupFailures > 0 ||
            result.EntityResults.Any(entity => entity.FailureCount > 0))
        {
            return ErrorCodes.Operation.PartialFailure;
        }

        return stopCode ??
            (result.Warnings.Any(w => w.Code == "REPORT_INCOMPLETE") ? ErrorCodes.Operation.FileAccessFailed : ErrorCodes.Operation.Internal);
    }

    /// <summary>
    /// The code of what stopped an import that may have written records. The importer can wrap it in an exception of its
    /// own, which says nothing about the code.
    /// </summary>
    internal static string CodeOf(Exception stop)
    {
        for (var cause = stop; ; cause = cause.InnerException)
        {
            var code = ExceptionMapper.Map(cause).Code;
            if (code != ErrorCodes.Operation.Internal || cause.InnerException is null)
                return DataCommandFailure.AfterWrites(code);
        }
    }

    /// <summary>Reports an import that ended as its result and what stopped it say.</summary>
    /// <returns>The exit code.</returns>
    public int Write()
    {
        var code = CodeOf(Result!, Stop);
        return code is null ? Write(null) : Write(code, Describe(code), Stop);
    }

    /// <summary>
    /// Reports an import that ended with <paramref name="code"/>. A write without an answer is more important, so then
    /// that is the code, unless the user cancelled: the counts say it too.
    /// </summary>
    /// <returns>The exit code.</returns>
    public int Write(string code, string message, Exception? cause)
    {
        if (code is not (ErrorCodes.Data.WriteUnconfirmed or ErrorCodes.Operation.Cancelled) && Result is not null && HasUnconfirmed(Result))
        {
            code = ErrorCodes.Data.WriteUnconfirmed;
            message = $"{Unconfirmed(Result)} {message}";
        }

        return Write(StructuredError.Create(code, message, debug ? cause?.StackTrace : null, debug: debug));
    }

    /// <summary>
    /// Reports an import that was cancelled while it ran. One that the user did not cancel ended without an answer, so
    /// writes may have been made that nobody confirmed.
    /// </summary>
    /// <returns>The exit code.</returns>
    public int WriteCancelled(string operation, bool byUser, Exception cause) => byUser
        ? Write(ErrorCodes.Operation.Cancelled,
            $"{operation} cancelled by user. Some writes may have been made. Check the target before you try again.", cause)
        : Write(ErrorCodes.Operation.WriteNotConfirmed,
            $"{ImportCommand.EndedWithoutAnswer().Message} Some writes may have been made. Check the target before you try again.", cause);

    /// <summary>Reports an import whose connections could not be closed. It had ended, so the counts are final.</summary>
    /// <returns>The exit code.</returns>
    public int WriteCleanupFailure(string operation, Exception? cause = null)
    {
        var failed = $"{ImportCommand.CleanupFailed(operation)} Check the target before you try again.";
        return Write(ErrorCodes.Operation.Internal, Stop is null ? failed : $"{Sentence(Stop.Message)} {failed}", cause);
    }

    private int Write(StructuredError? error)
    {
        if (outputFormat == OutputFormat.Json)
        {
            new JsonOutputWriter(debugMode: debug).WriteResult(
                new CommandResult<ImportOutput> { Success = error is null, Data = Describe(), Error = error });
        }
        else if (error is not null)
        {
            // The progress reporter has already said what happened.
            Console.Error.WriteLine($"  Code: {error.Code}");
        }

        return error is null ? ExitCodes.Success : ErrorExitCodes.Of(error.Code);
    }

    private static bool HasUnconfirmed(ImportResult result) =>
        result.RecordsUnconfirmed > 0 || result.DeferredUpdatesUnconfirmed > 0 ||
        result.Errors.Any(error => error.IsUnconfirmed) || result.EntityResults.Any(entity => entity.OutcomeUncertain);

    private static string Unconfirmed(ImportResult result)
    {
        var writes = result.RecordsUnconfirmed + result.DeferredUpdatesUnconfirmed;
        return $"Dataverse did not answer for {(writes > 0 ? $"{writes} write(s)" : "some of the writes")}, so they may have been made. " +
            "Check the target before you try again.";
    }

    private string Describe(string code)
    {
        var result = Result!;
        var parts = new List<string>();
        void Count(int count, string what)
        {
            if (count > 0)
                parts.Add($"{count} {what}");
        }

        Count(result.EntityResults.Sum(entity => entity.FailureCount), $"of {result.SourceRecordCount} record(s) failed");
        Count(result.RecordsIncomplete, "record(s) were written without a lookup, file or state");
        Count(result.RelationshipsFailed, "link(s) failed");
        Count(result.RelationshipsSkipped, "link(s) were left out");
        Count(result.RecordsNotAttempted, "record(s) were not tried");
        Count(result.DeferredUpdatesNotAttempted, "lookup update(s) were not tried");

        var sentences = new List<string>();
        if (code == ErrorCodes.Data.WriteUnconfirmed)
            sentences.Add(Unconfirmed(result));
        if (Stop is not null && code != ErrorCodes.Operation.PartialFailure)
            sentences.Add($"The import stopped: {Sentence(Stop.Message)}");
        if (parts.Count > 0)
            sentences.Add($"Not everything was written: {string.Join(", ", parts)}.");
        if (code == ErrorCodes.Operation.FileAccessFailed && Stop is null)
            sentences.Add("The report files are incomplete.");
        if (code == ErrorCodes.Operation.PartialFailure &&
            (Stop?.Message ?? result.Errors.FirstOrDefault(error => !string.IsNullOrWhiteSpace(error.Message))?.Message) is { } reason)
        {
            sentences.Add($"First error: {Sentence(reason)}");
        }

        return sentences.Count > 0 ? string.Join(' ', sentences) : "The import did not finish.";
    }

    private static string Sentence(string message)
    {
        var line = message.ReplaceLineEndings(" ").Trim();
        return line.EndsWith('.') ? line : line + ".";
    }

    private ImportOutput Describe()
    {
        var result = Result;
        var tables = result?.EntityResults ?? [];
        // What stopped the importer is the error of the envelope. It is no error of a record.
        var errors = (result?.Errors ?? [])
            .Where(error => Stop is null || error.EntityLogicalName is not null || error.RecordId is not null)
            .OrderBy(error => error.EntityLogicalName, StringComparer.Ordinal).ThenBy(error => error.RecordIndex ?? int.MaxValue)
            .ToList();
        var warnings = result?.Warnings ?? [];

        // A subset of the tables would look like all of them.
        var split = tables.Where(table => table.SuccessCount > 0).ToList();
        var known = split.Count > 0 && split.All(table => table.CreatedCount is not null && table.UpdatedCount is not null);

        return new ImportOutput
        {
            EntitiesExported = Exported?.EntitiesExported,
            RecordsExported = Exported?.RecordsExported,
            SourceRecordCount = result?.SourceRecordCount,
            RecordsImported = result?.RecordsImported,
            CreatedCount = known ? split.Sum(table => table.CreatedCount) : null,
            UpdatedCount = known ? split.Sum(table => table.UpdatedCount) : null,
            RecordsFailed = result is null ? null : tables.Sum(table => table.FailureCount),
            RecordsIncomplete = result?.RecordsIncomplete,
            RecordsUnconfirmed = result?.RecordsUnconfirmed,
            RecordsNotAttempted = result?.RecordsNotAttempted,
            RecordsSkipped = result is null ? null : tables.Sum(table => table.SkippedCount),
            DeferredUpdates = result?.RecordsUpdated,
            DeferredUpdatesUnconfirmed = result?.DeferredUpdatesUnconfirmed,
            DeferredUpdatesNotAttempted = result?.DeferredUpdatesNotAttempted,
            RelationshipsProcessed = result?.RelationshipsProcessed,
            RelationshipsFailed = result?.RelationshipsFailed,
            RelationshipsSkipped = result?.RelationshipsSkipped,
            UnresolvedLookupFailures = result?.UnresolvedLookupFailures,
            UnresolvedLookupsSkipped = result?.UnresolvedLookupsSkipped,
            DurationMs = result?.Duration.TotalMilliseconds,
            Entities = result is null ? null : tables.OrderBy(table => table.TierNumber).ThenBy(table => table.EntityLogicalName, StringComparer.Ordinal)
                .Select(table => new ImportedEntity
                {
                    Entity = table.EntityLogicalName,
                    RecordCount = table.RecordCount,
                    SuccessCount = table.SuccessCount,
                    CreatedCount = table.CreatedCount,
                    UpdatedCount = table.UpdatedCount,
                    FailedCount = table.FailureCount,
                    UnconfirmedCount = table.UnconfirmedCount,
                    NotAttemptedCount = table.NotAttemptedCount,
                    SkippedCount = table.SkippedCount
                }).ToList(),
            Errors = result is null ? null : errors.Take(MaxListed).Select(error => new ImportOutputError
            {
                Entity = error.EntityLogicalName,
                RecordId = error.RecordId,
                Phase = error.Phase.ToString(),
                IsUnconfirmed = error.IsUnconfirmed,
                // PPDS itself refuses some records, such as one with an unresolved lookup. The message says so.
                ErrorCode = error.IsUnconfirmed ? ErrorCodes.Data.WriteUnconfirmed : error.ErrorCode is null ? null : ErrorCodes.Data.RowRefused,
                Message = ConnectionStringRedactor.RedactExceptionMessage(error.Message),
                RefusedBatch = error.RefusedBatch
            }).ToList(),
            ErrorsOmitted = result is null ? null : Math.Max(0, errors.Count - MaxListed),
            Warnings = result is null ? null : warnings.Take(MaxListed).Select(warning => new DataWarning(warning)).ToList(),
            WarningsOmitted = result is null ? null : Math.Max(0, warnings.Count - MaxListed),
            ErrorReport = ErrorReport
        };
    }

    // A count is left out only when the importer did not say it.
    private sealed class ImportOutput
    {
        public int? EntitiesExported { get; init; }
        public int? RecordsExported { get; init; }
        public int? SourceRecordCount { get; init; }
        public int? RecordsImported { get; init; }
        public int? CreatedCount { get; init; }
        public int? UpdatedCount { get; init; }
        public int? RecordsFailed { get; init; }
        public int? RecordsIncomplete { get; init; }
        public int? RecordsUnconfirmed { get; init; }
        public int? RecordsNotAttempted { get; init; }
        public int? RecordsSkipped { get; init; }
        public int? DeferredUpdates { get; init; }
        public int? DeferredUpdatesUnconfirmed { get; init; }
        public int? DeferredUpdatesNotAttempted { get; init; }
        public int? RelationshipsProcessed { get; init; }
        public int? RelationshipsFailed { get; init; }
        public int? RelationshipsSkipped { get; init; }
        public int? UnresolvedLookupFailures { get; init; }
        public int? UnresolvedLookupsSkipped { get; init; }
        public double? DurationMs { get; init; }
        public List<ImportedEntity>? Entities { get; init; }
        public List<ImportOutputError>? Errors { get; init; }
        public int? ErrorsOmitted { get; init; }
        public List<DataWarning>? Warnings { get; init; }
        public int? WarningsOmitted { get; init; }
        public ImportReportFiles? ErrorReport { get; init; }
    }

    private sealed class ImportedEntity
    {
        public string Entity { get; init; } = "";
        public int RecordCount { get; init; }
        public int SuccessCount { get; init; }
        public int? CreatedCount { get; init; }
        public int? UpdatedCount { get; init; }
        public int FailedCount { get; init; }
        public int UnconfirmedCount { get; init; }
        public int NotAttemptedCount { get; init; }
        public int SkippedCount { get; init; }
    }

    private sealed class ImportOutputError
    {
        public string? Entity { get; init; }
        public Guid? RecordId { get; init; }
        public string? Phase { get; init; }
        public bool IsUnconfirmed { get; init; }
        public string? ErrorCode { get; init; }
        public string Message { get; init; } = "";
        public RefusedBatch? RefusedBatch { get; init; }
    }
}

/// <summary>The files of <c>--error-report</c>. A file that was not written is null.</summary>
internal sealed record ImportReportFiles(string? ErrorsPath, string? ProgressPath, string? SummaryPath);

/// <summary>A warning of an export or an import, as the JSON output shows it.</summary>
internal sealed class DataWarning(ImportWarning warning)
{
    /// <summary>One of <see cref="ImportWarningCodes"/>.</summary>
    public string Code { get; } = warning.Code;
    public string? Entity { get; } = warning.Entity;
    public string Message { get; } = ConnectionStringRedactor.RedactExceptionMessage(warning.Message);
    public string? Impact { get; } = warning.Impact;
}

/// <summary>What the data commands share to report an error that stopped them.</summary>
internal static class DataCommandFailure
{
    /// <summary>
    /// The code to report for an error after records were written. Exit codes 3 and 11 say that nothing was changed, so
    /// an error that would give one of them is a defect here: the input was checked before the first write.
    /// </summary>
    internal static string AfterWrites(string code) =>
        ErrorExitCodes.Of(code) is ExitCodes.InvalidArguments or ExitCodes.ConfirmationRequired ? ErrorCodes.Operation.Internal : code;

    /// <summary>
    /// What stopped a command, as the error to report: a cancellation by the user says which command was cancelled, and
    /// one that nobody asked for is a request that got no answer.
    /// </summary>
    internal static Exception Name(Exception failure, string operation, CancellationToken cancellationToken) =>
        failure is not OperationCanceledException ? failure
        : cancellationToken.IsCancellationRequested ? new PpdsException(ErrorCodes.Operation.Cancelled, $"{operation} cancelled by user.", failure)
        : ImportCommand.EndedWithoutAnswer();

    /// <summary>
    /// Reports an error that stopped <c>data schema</c> or <c>data export</c>, which write nothing to an environment: as
    /// the last progress event on stderr, and with its code as the result on stdout in JSON.
    /// </summary>
    /// <returns>The exit code of the error.</returns>
    internal static int Report(
        Exception failure, string operation, IProgressReporter progress, OutputFormat outputFormat, bool debug, CancellationToken cancellationToken)
    {
        var error = Name(failure, operation, cancellationToken);
        var (mapped, exitCode) = ExceptionMapper.MapWithExitCode(error, debug: debug);
        progress.Error(error, failure is OperationCanceledException ? null : $"{operation} failed");
        if (outputFormat == OutputFormat.Json)
        {
            ServiceFactory.CreateOutputWriter(outputFormat, debug).WriteError(mapped);
        }
        else
        {
            Console.Error.WriteLine($"  Code: {mapped.Code}");
            if (debug)
                Console.Error.WriteLine(failure.StackTrace);
        }

        return exitCode;
    }
}
