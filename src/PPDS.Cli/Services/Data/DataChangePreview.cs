using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.Data;

/// <summary>What a <see cref="DataChange"/> does to its records.</summary>
public enum DataChangeKind
{
    /// <summary>Writes the given values.</summary>
    Update,

    /// <summary>Deletes the records.</summary>
    Delete
}

/// <summary>The exact change <c>data update</c> or <c>data delete</c> would make.</summary>
/// <param name="Kind">What is done.</param>
/// <param name="Entity">Logical name of the table.</param>
/// <param name="Records">The records, each once; for an update, each with the values to write.</param>
public sealed record DataChange(DataChangeKind Kind, string Entity, IReadOnlyList<Entity> Records);

/// <summary>A <see cref="DataChange"/> next to the records as they are now.</summary>
/// <param name="Change">The change.</param>
/// <param name="Records">Each record of the change, in its order.</param>
/// <param name="ReviewCode">
/// Stands for the environment, the change and the version of each record; null when <paramref name="NoReviewCodeReason"/>
/// says why there is none. It holds no data of the records.
/// </param>
/// <param name="NoReviewCodeReason">Why there is no code, or null.</param>
public sealed record DataChangePreview(
    DataChange Change, IReadOnlyList<UpdatePreviewRecord> Records, string? ReviewCode, string? NoReviewCodeReason)
{
    /// <summary>The records as they were read.</summary>
    internal IReadOnlyList<RecordState> States { get; init; } = [];
}

/// <summary>One record at the time it was read.</summary>
/// <param name="Id">The record's id.</param>
/// <param name="Name">The value of the table's primary name column, if known.</param>
/// <param name="Found">False when Dataverse returned no such record.</param>
/// <param name="Version">The row version, which Dataverse raises on every write to the record; null when it gave none.</param>
/// <param name="Values">
/// A hash of the current values of the columns an update writes. Some of them are kept in another table, such as the
/// address of an account: a write there changes the value and not the row version.
/// </param>
public sealed record RecordState(Guid Id, string? Name, bool Found, long? Version, string Values);

/// <summary>
/// The records are not as they were in the preview, so nothing was written (#1705).
/// </summary>
public sealed class RecordsChangedException : PpdsException
{
    /// <summary>Initializes a new instance of the <see cref="RecordsChangedException"/> class.</summary>
    /// <param name="change">The change that was refused.</param>
    /// <param name="records">The records known to differ, as they are now; empty when it cannot be told which ones do.</param>
    /// <param name="complete">Whether these are all the records that differ.</param>
    public RecordsChangedException(DataChange change, IReadOnlyList<RecordState> records, bool complete)
        : base(ErrorCodes.Operation.SelectionChanged,
            (records.Count == 0
                ? $"The records of '{change.Entity}' are not the ones of the preview, or not as they were in it. Which ones differ cannot be told."
                : complete
                    ? $"{records.Count} of the {change.Records.Count} record(s) of '{change.Entity}' changed after the preview."
                    : $"At least {records.Count} of the record(s) of '{change.Entity}' changed after the preview.") +
            " Nothing was changed. Run the command again with --dry-run and check the new preview.")
    {
        Records = records;
    }

    /// <summary>The records known to differ, as they are now. Empty when it cannot be told which ones do.</summary>
    public IReadOnlyList<RecordState> Records { get; }
}
