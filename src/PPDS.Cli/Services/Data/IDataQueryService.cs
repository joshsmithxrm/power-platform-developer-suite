using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;

namespace PPDS.Cli.Services.Data;

/// <summary>
/// Service for resolving and fetching Dataverse records used by data mutation commands
/// (Delete, Truncate, Update). All pool access and FetchXML/QueryExpression logic
/// lives here — commands are thin wrappers that only own UI concerns.
/// </summary>
public interface IDataQueryService
{
    /// <summary>
    /// Resolves a single record ID from an alternate-key string of the form
    /// <c>field1=value1,field2=value2</c>.
    /// </summary>
    /// <param name="entity">Logical name of the entity.</param>
    /// <param name="keyString">Comma-separated field=value pairs that uniquely identify the record.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The record GUID when exactly one record matches, or <see langword="null"/> if none matches.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Validation.KeyMatchesMultipleRecords</c> when more than one record matches (two rows are asked
    /// for; the message says whether the columns are a defined alternate key of the table), and with
    /// <c>Query.ExecutionFailed</c> when the Dataverse call fails.
    /// </exception>
    Task<Guid?> ResolveByAlternateKeyAsync(
        string entity,
        string keyString,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ids of the records of <paramref name="entity"/> that the SQL condition <paramref name="whereFilter"/>
    /// selects, reading every page. The condition's structure is admitted by <see cref="DataFilter.Translate"/> before
    /// anything is read; then the table's column metadata is read and every column and value is admitted for its
    /// column's type (<see cref="AdmittedDataFilter.Bind"/>) before the first record is read.
    /// </summary>
    /// <param name="entity">Logical name of the entity.</param>
    /// <param name="whereFilter">SQL WHERE expression (without the <c>WHERE</c> keyword).</param>
    /// <param name="limit">
    /// Optional upper bound. Reading stops at the end of the first page on which more than <paramref name="limit"/> ids
    /// have been found, so the list then holds more than <paramref name="limit"/> ids (up to a page more) but not
    /// necessarily every match: a caller that refuses on it can say only that at least that many records match.
    /// Without it, every matching record is read.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of matching record GUIDs, each once.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Validation.FilterNotSupported</c> (or another code of <see cref="DataFilter.Translate"/>) and with
    /// <c>Query.FilterMetadataUnavailable</c> before any record is read, or <c>Query.ExecutionFailed</c> when the
    /// Dataverse call fails or the pages are inconsistent. A connection or sign-in that failed keeps its own code.
    /// </exception>
    Task<IReadOnlyList<Guid>> QueryIdsByFilterAsync(
        string entity,
        string whereFilter,
        int? limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Selects the records of <paramref name="whereFilter"/> again and refuses if they are not exactly
    /// <paramref name="confirmed"/>. A command calls it after the person confirmed the records of the preview and before
    /// it writes, because a record can start or stop matching while the confirmation waits.
    /// </summary>
    /// <param name="entity">Logical name of the entity.</param>
    /// <param name="whereFilter">The SQL condition the confirmed records were selected with.</param>
    /// <param name="limit">The limit the confirmed records were selected with.</param>
    /// <param name="confirmed">The ids that were confirmed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Operation.SelectionChanged</c> when the records differ, and as for
    /// <see cref="QueryIdsByFilterAsync"/> when they cannot be read.
    /// </exception>
    Task EnsureFilterSelectionUnchangedAsync(
        string entity,
        string whereFilter,
        int? limit,
        IReadOnlyCollection<Guid> confirmed,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads every record of <paramref name="change"/> as it is now, so that a person can judge the change before it is
    /// made, and gives the review code that stands for the change and these records.
    /// </summary>
    /// <param name="change">The change to preview.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Query.ExecutionFailed</c> when the records cannot be read.
    /// </exception>
    Task<DataChangePreview> PreviewChangeAsync(DataChange change, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the records of <paramref name="preview"/> again and refuses if one of them was written or deleted since. A
    /// command calls it after the person confirmed the preview and before it writes. A record written between this check
    /// and the command's own write is not noticed.
    /// </summary>
    /// <param name="preview">The preview that was confirmed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="RecordsChangedException">Thrown when a record differs. It names them.</exception>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Query.ExecutionFailed</c> when the records cannot be read.
    /// </exception>
    Task EnsureUnchangedAsync(DataChangePreview preview, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the records of <paramref name="change"/> and refuses unless <paramref name="reviewCode"/> is the code of a
    /// preview of the same change, and the records are still as they were in that preview. A record written between this
    /// check and the command's own write is not noticed.
    /// </summary>
    /// <param name="change">The change about to be made.</param>
    /// <param name="reviewCode">The code the preview gave.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="RecordsChangedException">Thrown when a record differs. It names them.</exception>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Validation.InvalidValue</c> when the code is not one, or is for another change, and with
    /// <c>Query.ExecutionFailed</c> when the records cannot be read.
    /// </exception>
    Task EnsureReviewedAsync(DataChange change, string reviewCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// The values of a record to create, as a person can judge them: with the labels of choices and the table of a lookup
    /// that can point to several. Reads metadata only.
    /// </summary>
    /// <param name="record">The record as it would be sent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Each value, in the order of the record.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Query.ExecutionFailed</c> when the metadata cannot be read.
    /// </exception>
    Task<IReadOnlyList<NewRecordValue>> PreviewNewRecordAsync(
        Microsoft.Xrm.Sdk.Entity record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches a batch of record IDs for the truncate loop (primary-key column only, no filter).
    /// </summary>
    /// <param name="entity">Logical name of the entity.</param>
    /// <param name="batchSize">Maximum number of IDs to return in this batch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of record GUIDs (may be empty when the entity is fully deleted).</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Query.ExecutionFailed</c> when the Dataverse call fails.
    /// </exception>
    Task<IReadOnlyList<Guid>> FetchBatchIdsAsync(
        string entity,
        int batchSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the total number of records in the entity using an aggregate FetchXML count.
    /// </summary>
    /// <param name="entity">Logical name of the entity.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Record count (0 when the entity is empty).</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>Query.ExecutionFailed</c> when the Dataverse call fails.
    /// </exception>
    Task<int> CountRecordsAsync(
        string entity,
        CancellationToken cancellationToken = default);
}
