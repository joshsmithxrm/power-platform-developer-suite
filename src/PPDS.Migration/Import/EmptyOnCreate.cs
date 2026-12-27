using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;

namespace PPDS.Migration.Import;

/// <summary>
/// The columns that the file marks as empty and that Dataverse would fill in a new record. A record that is created gets
/// an explicit empty value there. A record that exists is never sent one, so its values stay.
/// </summary>
internal static class EmptyOnCreate
{
    /// <summary>The marked columns of a record that must be sent as empty when it is created.</summary>
    internal static IEnumerable<string> Columns(
        ImportContext context, Entity source, IReadOnlyDictionary<string, FieldValidity> fields) =>
        context.Data.EmptyColumns.TryGetValue(source, out var marked)
            ? marked.Where(column => fields.TryGetValue(column, out var field) && field is
                { IsValidForCreate: true, HasCreateDefault: true, IsSystemRequired: false, IsSecured: false })
            : [];

    /// <summary>
    /// The records of an upsert that have such a column and that the target does not have. They can be sent as creates: if
    /// one exists after all, Dataverse refuses it, where an upsert would clear its values. A record is left out if the
    /// target could not be asked, or if the file has its id twice. Without such columns there is no query.
    /// </summary>
    internal static async Task<IReadOnlySet<Entity>> FindNewAsync(
        string table, IReadOnlyList<Entity> records, IReadOnlyDictionary<string, FieldValidity> fields, ImportContext context,
        IDataverseConnectionPool pool, ILogger? logger, CancellationToken cancellationToken)
    {
        var candidates = records.Where(record => record.Id != Guid.Empty && Columns(context, record, fields).Any()).ToArray();
        var found = new ConcurrentDictionary<Entity, byte>(ReferenceEqualityComparer.Instance);
        if (candidates.Length > 0)
        {
            var occurrences = records.GroupBy(record => record.Id).ToDictionary(group => group.Key, group => group.Count());
            var key = TieredImporter.PrimaryKeyOf(context.Data.Schema, table);
            await Parallel.ForEachAsync(
                candidates.Where(record => occurrences[record.Id] == 1).Chunk(StatusReasonProcessor.IdsPerQuery),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, pool.GetTotalRecommendedParallelism()),
                    CancellationToken = cancellationToken
                },
                async (chunk, ct) =>
                {
                    try
                    {
                        var query = new QueryExpression(table) { ColumnSet = new ColumnSet(key) };
                        query.Criteria.AddCondition(key, ConditionOperator.In, chunk.Select(record => (object)record.Id).ToArray());
                        var response = (RetrieveMultipleResponse)await pool.ExecuteAsync(
                            new RetrieveMultipleRequest { Query = query }, ct).ConfigureAwait(false);
                        var existing = response.EntityCollection.Entities.Select(record => record.Id).ToHashSet();
                        foreach (var record in chunk)
                        {
                            if (existing.Contains(record.Id)) context.CreateDefaults.AddExisting(table, record.Id);
                            else found[record] = 0;
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        // These records are upserted without the empty values, and the warning about defaults counts them.
                        // If the sign-in is lost, that write says so and counts the records.
                        logger?.LogWarning(ex, "Could not ask which of {Count} {Entity} records exist", chunk.Length, table);
                    }
                }).ConfigureAwait(false);
        }

        return found.Keys.ToHashSet<Entity>(ReferenceEqualityComparer.Instance);
    }
}
