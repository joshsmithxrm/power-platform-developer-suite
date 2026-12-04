using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Migration.Formats;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Reports a migration schema that holds a per-table or per-field setting PPDS cannot read exactly (#2081): one coded
/// error (<see cref="ErrorCodes.Validation.SchemaAttributeInvalid"/>) and the invalid-arguments exit code.
/// </summary>
internal static class SchemaAttributeRefusal
{
    /// <summary>The coded error for <paramref name="ex"/>; its message names the table, the attribute as written and the accepted values.</summary>
    internal static PpdsException ToPpdsException(SchemaAttributeException ex) =>
        new(ErrorCodes.Validation.SchemaAttributeInvalid, ex.Message, ex);

    /// <summary>Writes the coded error to the command's error output and returns the exit code.</summary>
    internal static int Report(SchemaAttributeException ex, OutputFormat outputFormat, bool debug)
    {
        var coded = ToPpdsException(ex);
        var writer = ServiceFactory.CreateOutputWriter(outputFormat, debug);
        writer.WriteError(ExceptionMapper.Map(coded, debug: debug));
        return ExceptionMapper.ToExitCode(coded);
    }
}
