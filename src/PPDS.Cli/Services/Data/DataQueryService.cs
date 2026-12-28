using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Models;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Data;

/// <summary>
/// Implements <see cref="IDataQueryService"/> using the connection pool for all Dataverse access.
/// All business-query logic for Delete, Truncate, and Update commands lives here (Constitution A1).
/// </summary>
public sealed class DataQueryService : IDataQueryService
{
    private const string VersionColumn = "versionnumber";

    /// <summary>How many records are asked for by id at a time; a request takes a limited number of values.</summary>
    private const int RecordsPerRead = 500;

    private readonly IDataverseConnectionPool _pool;
    private readonly ICachedMetadataProvider _metadata;
    private readonly ILogger<DataQueryService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="DataQueryService"/>.
    /// </summary>
    /// <param name="pool">The Dataverse connection pool.</param>
    /// <param name="metadata">The table metadata a filter's columns and values are checked against.</param>
    /// <param name="logger">Logger instance.</param>
    public DataQueryService(IDataverseConnectionPool pool, ICachedMetadataProvider metadata, ILogger<DataQueryService> logger)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<Guid?> ResolveByAlternateKeyAsync(
        string entity,
        string keyString,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity)) throw new ArgumentNullException(nameof(entity));
        if (string.IsNullOrWhiteSpace(keyString)) throw new ArgumentNullException(nameof(keyString));

        // Two rows are asked for, so a key that is not unique is seen and refused rather than resolved to one
        // arbitrary record (#1918).
        var query = new QueryExpression(entity)
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 2
        };

        var keyColumns = new List<string>();
        foreach (var pair in keyString.Split(','))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2)
            {
                throw new PpdsValidationException("keyString",
                    $"Invalid key format: '{pair}'. Expected field=value.");
            }

            // Logical names are always lower case; the name is accepted in any case, as in --filter and --set.
            var column = parts[0].Trim().ToLowerInvariant();
            keyColumns.Add(column);
            query.Criteria.AddCondition(column, ConditionOperator.Equal, parts[1].Trim());
        }

        _logger.LogDebug("Resolving alternate key for entity {Entity}", entity);

        try
        {
            Microsoft.Xrm.Sdk.EntityCollection results;
            await using (var client = await _pool.GetClientAsync(cancellationToken: cancellationToken))
            {
                results = await client.RetrieveMultipleAsync(query, cancellationToken);
            }

            if (results.Entities.Count > 1)
            {
                throw new PpdsException(ErrorCodes.Validation.KeyMatchesMultipleRecords,
                    await DescribeAmbiguousKeyAsync(entity, keyColumns, results.Entities.Count, cancellationToken));
            }

            return results.Entities.Count == 1 ? results.Entities[0].Id : null;
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve alternate key for entity {Entity}", entity);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"Failed to resolve alternate key for '{entity}': {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public async Task EnsureFilterSelectionUnchangedAsync(
        string entity,
        string whereFilter,
        int? limit,
        IReadOnlyCollection<Guid> confirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmed);

        var current = await QueryIdsByFilterAsync(entity, whereFilter, limit, cancellationToken);
        if (new HashSet<Guid>(confirmed).SetEquals(current))
            return;

        // With a limit the second read can stop early, so the message gives no counts of what changed.
        throw new PpdsException(ErrorCodes.Operation.SelectionChanged,
            $"The records of '{entity}' that match the filter changed after the preview, so they are not the " +
            $"{confirmed.Count} you confirmed. Nothing was changed. Run the command again and check the new preview.");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> QueryIdsByFilterAsync(
        string entity,
        string whereFilter,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity)) throw new ArgumentNullException(nameof(entity));
        if (string.IsNullOrWhiteSpace(whereFilter)) throw new ArgumentNullException(nameof(whereFilter));

        // The structure is admitted before anything is read; then the table's columns are read (metadata, no record),
        // and every column and value of the filter is admitted for its column's type, before the first record is read.
        var admitted = DataFilter.Translate(entity, whereFilter);
        var columns = await ReadColumnsAsync(admitted.EntityName, cancellationToken);
        var filter = admitted.Bind(columns);

        _logger.LogDebug("Querying IDs for entity {Entity} with a filter of {Count} condition(s)",
            filter.EntityName, filter.ConditionCount);

        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        var page = 1;
        string? pagingCookie = null;

        try
        {
            // One client for the whole read: a pool of several profiles could answer the pages as different users, who
            // may see different records, and a page would then skip or repeat some.
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            while (true)
            {
                var results = await client.RetrieveMultipleAsync(
                    new FetchExpression(filter.ToFetchXml(page, pagingCookie)), cancellationToken);

                foreach (var record in results.Entities)
                {
                    var id = record.Contains(filter.PrimaryIdAttribute) && record[filter.PrimaryIdAttribute] is Guid value
                        ? value
                        : record.Id;
                    if (!seen.Add(id))
                    {
                        throw new PpdsException(ErrorCodes.Query.ExecutionFailed,
                            $"A record of '{filter.EntityName}' came back twice while the matching records were read " +
                            "page by page, so the set of records is not certain. Nothing was changed. Run the command again.");
                    }

                    ids.Add(id);
                }

                // With --max-affected: once more than the limit is found the caller refuses, so the rest is not read. The list
                // then holds more than the limit (up to the end of this page), not necessarily every match.
                if (limit.HasValue && ids.Count > limit.Value)
                    return ids;

                if (!results.MoreRecords)
                    return ids;

                if (results.Entities.Count == 0)
                {
                    throw new PpdsException(ErrorCodes.Query.ExecutionFailed,
                        $"Dataverse reported more records of '{filter.EntityName}' but returned an empty page, so not " +
                        "every matching record could be read. Nothing was changed.");
                }

                page++;
                pagingCookie = results.PagingCookie;
            }
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query IDs for entity {Entity}", filter.EntityName);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"Failed to query records for '{filter.EntityName}': {ex.Message}", ex);
        }
    }

    private async Task<IReadOnlyList<AttributeMetadataDto>> ReadColumnsAsync(string entity, CancellationToken cancellationToken)
    {
        IReadOnlyList<AttributeMetadataDto>? columns;
        try
        {
            columns = await _metadata.GetAttributesAsync(entity, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never fall back to a filter without types: refuse.
            _logger.LogError(ex, "Failed to read the column metadata of entity {Entity}", entity);
            var code = ExceptionMapper.CodeOfFailedRead(ex, ErrorCodes.Query.FilterMetadataUnavailable);
            throw new PpdsException(code,
                code == ErrorCodes.Query.FilterMetadataUnavailable
                    ? $"The columns of '{entity}' could not be read (does the table exist?), so the filter's values cannot be " +
                      "checked against their column types. Nothing was read or changed."
                    : $"The columns of '{entity}' could not be read: {ex.Message.TrimEnd('.')}. Nothing was read or changed.", ex);
        }

        if (columns is null || columns.Count == 0)
        {
            throw new PpdsException(ErrorCodes.Query.FilterMetadataUnavailable,
                $"No columns were found for '{entity}', so the filter's values cannot be checked against their column " +
                "types. Nothing was read or changed.");
        }

        return columns;
    }

    /// <inheritdoc />
    public async Task<DataChangePreview> PreviewChangeAsync(DataChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        try
        {
            var columns = (await _metadata.GetAttributesAsync(change.Entity, cancellationToken))
                .ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase);
            var (organization, current) = await ReadRecordsAsync(change, columns, cancellationToken);
            var states = States(change, columns, current);
            var records = change.Records.Select((record, index) =>
            {
                var row = current.GetValueOrDefault(record.Id);
                return new UpdatePreviewRecord(
                    record.Id, states[index].Name, row != null,
                    record.Attributes.Select(value => PreviewValue(value.Key, value.Value, row, columns.GetValueOrDefault(value.Key))).ToList());
            }).ToList();

            var reason = NoReviewCodeReason(organization, states);
            return new DataChangePreview(
                change, records, reason == null ? ReviewCode.Create(organization!, change, states) : null, reason) { States = states };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to read the current records of entity {Entity}", change.Entity);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"The current values of the records in '{change.Entity}' could not be read, so there is no preview of the change: " +
                $"{ex.Message} Nothing was changed.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NewRecordValue>> PreviewNewRecordAsync(Entity record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            var columns = (await _metadata.GetAttributesAsync(record.LogicalName, cancellationToken))
                .ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase);
            return record.Attributes
                .Select(value => new NewRecordValue(value.Key, UpdatePreviewValue.From(value.Value, columns.GetValueOrDefault(value.Key))))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to read the columns of entity {Entity}", record.LogicalName);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"The columns of '{record.LogicalName}' could not be read, so there is no preview of the new record: " +
                $"{ex.Message} Nothing was created.", ex);
        }
    }

    /// <inheritdoc />
    public async Task EnsureUnchangedAsync(DataChangePreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);

        var (_, now) = await ReadStatesAsync(preview.Change, cancellationToken);
        var changed = preview.States.Zip(now)
            .Where(pair => pair.First.Found != pair.Second.Found || pair.First.Version != pair.Second.Version ||
                pair.First.Values != pair.Second.Values)
            .Select(pair => pair.Second with { Name = pair.Second.Name ?? pair.First.Name })
            .ToList();
        if (changed.Count > 0)
        {
            throw new RecordsChangedException(preview.Change, changed, complete: true);
        }
    }

    /// <inheritdoc />
    public async Task EnsureReviewedAsync(DataChange change, string reviewCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(reviewCode);

        var (organization, states) = await ReadStatesAsync(change, cancellationToken);
        ReviewCode.Ensure(reviewCode, organization ?? "", change, states);
    }

    private async Task<(string? Organization, IReadOnlyList<RecordState> States)> ReadStatesAsync(
        DataChange change, CancellationToken cancellationToken)
    {
        try
        {
            var columns = (await _metadata.GetAttributesAsync(change.Entity, cancellationToken))
                .ToDictionary(c => c.LogicalName, StringComparer.OrdinalIgnoreCase);
            var (organization, current) = await ReadRecordsAsync(change, columns, cancellationToken);
            return (organization, States(change, columns, current));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to read the records of entity {Entity} again", change.Entity);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"The records in '{change.Entity}' could not be read again, so it is not known whether they changed after the preview: " +
                $"{ex.Message} Nothing was changed.", ex);
        }
    }

    /// <summary>The records of <paramref name="change"/> that Dataverse returns, by id, and the environment that answered.</summary>
    private async Task<(string? Organization, Dictionary<Guid, Entity> Records)> ReadRecordsAsync(
        DataChange change,
        Dictionary<string, AttributeMetadataDto> columns,
        CancellationToken cancellationToken)
    {
        var idColumn = columns.Values.First(c => c.IsPrimaryId).LogicalName;
        var readable = change.Records.SelectMany(r => r.Attributes.Keys)
            .Append(NameColumn(columns))
            .Append(VersionColumn)
            .OfType<string>()
            .Where(field => columns.TryGetValue(field, out var column) && column.IsValidForRead)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // One client, so one environment and one user, answers for all of them.
        await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
        var records = new Dictionary<Guid, Entity>(change.Records.Count);
        foreach (var ids in change.Records.Select(r => r.Id).Chunk(RecordsPerRead))
        {
            var query = new QueryExpression(change.Entity) { ColumnSet = new ColumnSet(readable) };
            query.Criteria.AddCondition(idColumn, ConditionOperator.In, ids.Cast<object>().ToArray());
            var result = await client.RetrieveMultipleAsync(query, cancellationToken);
            if (result.MoreRecords)
            {
                throw new InvalidOperationException("Dataverse returned only a part of the records.");
            }

            foreach (var record in result.Entities)
            {
                records[record.Id] = record;
            }
        }

        var organization = client.ConnectedOrgId is { } id && id != Guid.Empty ? id.ToString("D") : null;
        return (organization, records);
    }

    private static IReadOnlyList<RecordState> States(
        DataChange change, Dictionary<string, AttributeMetadataDto> columns, Dictionary<Guid, Entity> current)
    {
        var name = NameColumn(columns);
        return change.Records.Select(record => current.TryGetValue(record.Id, out var row)
            ? new RecordState(record.Id, name == null ? null : row.GetAttributeValue<string>(name), Found: true,
                row.Contains(VersionColumn) ? row[VersionColumn] as long? : null,
                ReviewCode.HashValues(row, record.Attributes.Keys))
            : new RecordState(record.Id, Name: null, Found: false, Version: null, Values: "")).ToList();
    }

    private static string? NoReviewCodeReason(string? organization, IReadOnlyList<RecordState> states)
    {
        var missing = states.Count(s => !s.Found);
        if (missing > 0)
        {
            return $"{missing} of the {states.Count} record(s) do not exist or cannot be read. Take them out to get a review code.";
        }

        if (states.Any(s => s.Version == null))
        {
            return "Dataverse gives no row version for this table, so not every change made after this preview would be noticed.";
        }

        return organization == null ? "Dataverse did not say which environment this is." : null;
    }

    private static UpdatePreviewChange PreviewValue(string field, object? next, Entity? row, AttributeMetadataDto? column)
    {
        var value = row != null && row.Contains(field) ? row[field] : null;
        var current = UpdatePreviewValue.From(value, column);
        return new UpdatePreviewChange(
            field,
            current,
            UpdatePreviewValue.From(next, column),
            CurrentUnknown: row == null || current.IsNotShown ||
                (value == null && (column is not { IsValidForRead: true } || column.IsSecured)));
    }

    private static string? NameColumn(Dictionary<string, AttributeMetadataDto> columns) =>
        columns.Values.FirstOrDefault(c => c.IsPrimaryName && c.IsValidForRead)?.LogicalName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> FetchBatchIdsAsync(
        string entity,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity)) throw new ArgumentNullException(nameof(entity));
        if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be at least 1.");

        var primaryKey = $"{entity}id";

        var query = new QueryExpression(entity)
        {
            ColumnSet = new ColumnSet(primaryKey),
            TopCount = batchSize
        };

        _logger.LogDebug("Fetching batch of up to {BatchSize} IDs for entity {Entity}", batchSize, entity);

        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            var result = await client.RetrieveMultipleAsync(query, cancellationToken);
            return result.Entities.Select(e => e.Id).ToList();
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch batch IDs for entity {Entity}", entity);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"Failed to fetch records for '{entity}': {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public async Task<int> CountRecordsAsync(
        string entity,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity)) throw new ArgumentNullException(nameof(entity));

        var fetchXml = $@"<fetch aggregate='true'>
                <entity name='{entity}'>
                    <attribute name='{entity}id' alias='count' aggregate='count' />
                </entity>
            </fetch>";

        _logger.LogDebug("Counting records for entity {Entity}", entity);

        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            var result = await client.RetrieveMultipleAsync(new FetchExpression(fetchXml), cancellationToken);

            if (result.Entities.Count > 0 && result.Entities[0].Contains("count"))
            {
                var countValue = result.Entities[0]["count"];
                if (countValue is AliasedValue aliased)
                {
                    return Convert.ToInt32(aliased.Value);
                }
            }

            return 0;
        }
        catch (PpdsException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count records for entity {Entity}", entity);
            throw new PpdsException(ExceptionMapper.CodeOfFailedRead(ex),
                $"Failed to count records for '{entity}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Builds the refusal for a <c>--key</c> that matched more than one record. It says whether the key's columns are
    /// a defined alternate key of the table (read from the table's metadata), because the remedy differs: a defined
    /// key with duplicates means its index is not active yet; any other set of columns is not guaranteed unique.
    /// The message names the table and the columns, never the key's values or a record id.
    /// </summary>
    private async Task<string> DescribeAmbiguousKeyAsync(
        string entity,
        IReadOnlyList<string> keyColumns,
        int matchedAtLeast,
        CancellationToken cancellationToken)
    {
        var columns = string.Join(", ", keyColumns);
        var head = $"The key matches more than one record of '{entity}' (at least {matchedAtLeast}), so it does not " +
                   "name one record. Nothing was changed.";

        Microsoft.Xrm.Sdk.Metadata.EntityKeyMetadata[]? keys;
        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: cancellationToken);
            var response = (Microsoft.Xrm.Sdk.Messages.RetrieveEntityResponse)await client.ExecuteAsync(
                new Microsoft.Xrm.Sdk.Messages.RetrieveEntityRequest
                {
                    LogicalName = entity,
                    // Dataverse returns the alternate keys only together with the columns (#1770).
                    EntityFilters = Microsoft.Xrm.Sdk.Metadata.EntityFilters.Entity | Microsoft.Xrm.Sdk.Metadata.EntityFilters.Attributes,
                    RetrieveAsIfPublished = false
                },
                cancellationToken);
            keys = response.EntityMetadata?.Keys;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the alternate keys of entity {Entity}", entity);
            return $"{head} Whether the columns {columns} are an alternate key of the table could not be read. " +
                   "Use --id to name the record.";
        }

        var given = new HashSet<string>(keyColumns, StringComparer.OrdinalIgnoreCase);
        var match = keys?.FirstOrDefault(k =>
            k.KeyAttributes is { Length: > 0 } attributes &&
            attributes.Length == given.Count &&
            attributes.All(given.Contains));

        if (match is null)
        {
            return $"{head} The columns {columns} are not an alternate key of the table, so their values are not " +
                   "guaranteed to be unique. Use --id, or --key with the columns of an alternate key of the table.";
        }

        if (match.EntityKeyIndexStatus == Microsoft.Xrm.Sdk.EntityKeyIndexStatus.Active)
        {
            return $"{head} The columns {columns} are the alternate key '{match.LogicalName}' of the table and its " +
                   "index is active, yet more than one record matched. Use --id to name the record.";
        }

        return $"{head} The columns {columns} are the alternate key '{match.LogicalName}' of the table, but its index " +
               $"is not active ({match.EntityKeyIndexStatus}), so Dataverse does not yet keep the values unique. " +
               "Use --id, or remove the duplicates and wait until the key's index is active.";
    }
}
