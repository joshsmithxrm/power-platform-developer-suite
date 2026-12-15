using System.Threading;
using System.Threading.Tasks;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Export
{
    /// <summary>
    /// Interface for exporting data from Dataverse.
    /// </summary>
    public interface IExporter
    {
        /// <summary>
        /// Exports data based on a schema file.
        /// </summary>
        /// <param name="schemaPath">Path to the schema.xml file.</param>
        /// <param name="outputPath">Output ZIP file path.</param>
        /// <param name="options">Export options.</param>
        /// <param name="progress">Optional progress reporter.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The export result.</returns>
        /// <remarks>
        /// The archive is published only after the requested reads and the writer succeed.
        /// File downloads are optional and require a file transfer helper. Only ZIP supports file data.
        /// If a read or write fails, no archive is published. A file already at
        /// <paramref name="outputPath"/> is left unchanged. The result has <see cref="ExportResult.Success"/>
        /// set to <see langword="false"/> and one error for each failure.
        /// Cancellation observed before publishing leaves the destination unchanged.
        /// After publication the result remains successful even if a terminal notification fails.
        /// A failed error notification cannot replace the original export errors.
        /// </remarks>
        Task<ExportResult> ExportAsync(
            string schemaPath,
            string outputPath,
            ExportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Exports data using a pre-parsed schema.
        /// </summary>
        /// <param name="schema">The migration schema.</param>
        /// <param name="outputPath">Output ZIP file path.</param>
        /// <param name="options">Export options.</param>
        /// <param name="progress">Optional progress reporter.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The export result.</returns>
        /// <remarks>
        /// The archive is published only after the requested reads and the writer succeed.
        /// File downloads are optional and require a file transfer helper. Only ZIP supports file data.
        /// If a read or write fails, no archive is published. A file already at
        /// <paramref name="outputPath"/> is left unchanged. The result has <see cref="ExportResult.Success"/>
        /// set to <see langword="false"/> and one error for each failure.
        /// Cancellation observed before publishing leaves the destination unchanged.
        /// After publication the result remains successful even if a terminal notification fails.
        /// A failed error notification cannot replace the original export errors.
        /// </remarks>
        Task<ExportResult> ExportAsync(
            MigrationSchema schema,
            string outputPath,
            ExportOptions? options = null,
            IProgressReporter? progress = null,
            CancellationToken cancellationToken = default);
    }
}
