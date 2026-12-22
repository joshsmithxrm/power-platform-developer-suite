using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;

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

    /// <summary>
    /// Reads the schema file before the command connects, so a setting PPDS cannot read is refused before sign-in and
    /// before any request. Throws <see cref="SchemaAttributeException"/> for such a setting.
    /// </summary>
    internal static async Task<MigrationSchema> CheckSchemaFileAsync(string schemaPath, CancellationToken cancellationToken)
    {
        await using var provider = ServiceFactory.CreateAnalysisProvider();
        return await provider.GetRequiredService<ICmtSchemaReader>().ReadAsync(schemaPath, cancellationToken);
    }

    /// <summary>
    /// Reads only the schema inside a data archive before the command connects (the records are read later by the
    /// importer). Throws <see cref="SchemaAttributeException"/> for a setting PPDS cannot read.
    /// </summary>
    internal static async Task<MigrationSchema> CheckArchiveAsync(string archivePath, CancellationToken cancellationToken)
    {
        await using var provider = ServiceFactory.CreateAnalysisProvider();
        var reader = new CmtDataReader(provider.GetRequiredService<ICmtSchemaReader>());
        return await reader.ReadSchemaAsync(archivePath, cancellationToken);
    }

    /// <summary>Return a consistent refusal from preview, import and copy.</summary>
    internal static int Report(ImportRefusedException ex, OutputFormat outputFormat)
    {
        var writer = ServiceFactory.CreateOutputWriter(outputFormat);
        writer.WriteError(new StructuredError(ErrorCodes.Validation.SchemaInvalid, ex.Message,
            Target: ex.Reason == "SharedPluginDisable" ? "disableplugins" : null));
        return ExitCodes.InvalidArguments;
    }

    /// <summary>Writes the coded error to the command's error output and returns the exit code.</summary>
    internal static int Report(SchemaAttributeException ex, OutputFormat outputFormat, bool debug)
    {
        var coded = ToPpdsException(ex);
        var writer = ServiceFactory.CreateOutputWriter(outputFormat, debug);
        writer.WriteError(ExceptionMapper.Map(coded, debug: debug));
        return ExceptionMapper.ToExitCode(coded);
    }
}
