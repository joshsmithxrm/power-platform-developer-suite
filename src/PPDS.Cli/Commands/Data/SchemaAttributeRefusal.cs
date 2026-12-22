using System.Xml;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;

namespace PPDS.Cli.Commands.Data;

/// <summary>
/// Checks a migration schema before a command connects, and reports what stopped a command before it wrote anything. A
/// per-table or per-field setting PPDS cannot read exactly (#2081) is
/// <see cref="ErrorCodes.Validation.SchemaAttributeInvalid"/>, with the invalid-arguments exit code.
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

    /// <summary>
    /// Reports an error that stopped a command before it wrote anything (#2118): one error with its code, also in text,
    /// and the exit code that belongs to it. An archive or a mapping file that cannot be read is invalid input.
    /// </summary>
    /// <param name="ex">What stopped the command.</param>
    /// <param name="outputFormat">The output format.</param>
    /// <param name="debug">Whether to add the stack trace.</param>
    /// <param name="note">What else the user should know, for example that nothing was written.</param>
    internal static int Report(Exception ex, OutputFormat outputFormat, bool debug = false, string? note = null)
    {
        var coded = ex switch
        {
            SchemaAttributeException schemaAttribute => ToPpdsException(schemaAttribute),
            InvalidDataException or XmlException => new PpdsException(ErrorCodes.Validation.SchemaInvalid, ex.Message, ex),
            _ => ex
        };
        var mapped = ExceptionMapper.Map(coded);
        var details = debug ? string.Join(Environment.NewLine, new[] { note, ex.StackTrace }.OfType<string>()) : note;
        var error = StructuredError.Create(mapped.Code, mapped.Message, details, mapped.Target, debug);

        ServiceFactory.CreateOutputWriter(outputFormat, debug).WriteError(error);
        if (outputFormat != OutputFormat.Json && !debug)
        {
            // The text writer names the code only with --debug.
            Console.Error.WriteLine($"  Code: {error.Code}");
        }

        return ExceptionMapper.ToExitCode(coded);
    }
}
