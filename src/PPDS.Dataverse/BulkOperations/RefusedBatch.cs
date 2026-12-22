namespace PPDS.Dataverse.BulkOperations;

/// <summary>
/// The batch of a record that failed because Dataverse refused its whole batch with one error. The error can be about any
/// record of the batch, so on its own it does not show that this record is wrong.
/// </summary>
/// <param name="RecordCount">The number of records in the batch.</param>
/// <param name="NothingWritten">
/// Whether it is certain that no record of the batch was written: a batch of a standard table is one transaction. False for
/// other tables, and when the type of the table could not be read.
/// </param>
/// <param name="HasIdInError">Whether the error contains the ID of this record, or an ID that one of its lookups holds.</param>
public sealed record RefusedBatch(int RecordCount, bool NothingWritten, bool HasIdInError);
