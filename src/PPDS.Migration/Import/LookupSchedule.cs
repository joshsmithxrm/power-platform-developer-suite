using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Constants;
using PPDS.Migration.Models;

namespace PPDS.Migration.Import;

/// <summary>
/// Decides from the records themselves, before anything is written, which lookup values wait for the deferred
/// phase: only those naming a record this import writes later. Refuses data that no order can write because
/// Dataverse requires the lookup when it creates the record.
/// </summary>
internal sealed class LookupSchedule
{
    private readonly Dictionary<string, int> _order = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<Guid>> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _required = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<Guid, int>> _levels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Entity, Dictionary<string, EntityReference>> _heldBack = new(ReferenceEqualityComparer.Instance);
    private readonly ImportContext _context;
    private readonly Func<EntityReference, EntityReference?> _mapUser;
    private readonly Func<string, bool> _notSent;
    private readonly Func<string, string, ImportMode, bool> _canWrite;

    /// <summary>
    /// The schema with each lookup marked required only if the target enforces it, or null when nothing changes.
    /// The archive's flag also covers business-required columns, which Dataverse does not enforce on SDK writes.
    /// It stands only for columns the target metadata does not describe.
    /// </summary>
    internal static MigrationSchema? ApplyTargetRequirements(MigrationSchema schema, FieldMetadataCollection metadata)
    {
        bool Differs(EntitySchema table, FieldSchema field) => field.IsLookup &&
            metadata.TryGetFieldValidity(table.LogicalName, field.LogicalName, out var info) &&
            info.IsSystemRequired != field.IsRequired;
        if (!schema.Entities.Any(t => t.Fields.Any(f => Differs(t, f)))) return null;
        return new MigrationSchema
        {
            Version = schema.Version, GeneratedAt = schema.GeneratedAt,
            Entities = schema.Entities.Select(t => t.WithFields(t.Fields
                .Select(f => Differs(t, f) ? f.WithRequired(!f.IsRequired) : f).ToArray())).ToArray()
        };
    }

    /// <param name="context">The import, with its plan, data and target metadata.</param>
    /// <param name="mapUser">Applies the user mapping, or returns null.</param>
    /// <param name="notSent">True for a column the import options remove from every write.</param>
    /// <param name="canWrite">Whether the target lets a table's column be set by an operation.</param>
    /// <param name="token">Cancels the scan.</param>
    internal LookupSchedule(ImportContext context, Func<EntityReference, EntityReference?> mapUser,
        Func<string, bool> notSent, Func<string, string, ImportMode, bool> canWrite, CancellationToken token)
    {
        _context = context;
        _mapUser = mapUser;
        _notSent = notSent;
        _canWrite = canWrite;
        var data = context.Data;
        for (var position = 0; position < context.Plan.Tiers.Count; position++)
            foreach (var table in context.Plan.Tiers[position].Entities)
                _order[table] = position;

        foreach (var table in data.Schema.Entities)
        {
            var name = table.LogicalName;
            if (table.ImportMode == ImportMode.Skip || !_order.ContainsKey(name) ||
                !data.EntityData.TryGetValue(name, out var records))
                continue;
            var ids = _rows[name] = new HashSet<Guid>();
            foreach (var row in records)
            {
                token.ThrowIfCancellationRequested();
                ids.Add(row.Id);
            }

            // An update leaves the required value the record already has, so only a write that can create needs it.
            if ((table.ImportMode ?? context.Options.Mode) == ImportMode.Update) continue;
            var required = context.TargetFieldMetadata.GetFieldsForEntity(name)
                .Where(field => field.Value.IsSystemRequired && field.Value.IsValidForCreate && !notSent(field.Key))
                .Select(field => field.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (required.Count > 0) _required[name] = required;
        }

        // Look at the records, not the columns: a polymorphic lookup might name another table, or a record
        // outside this import. No recursion, so a long chain cannot exhaust the stack.
        var dependents = new Dictionary<Row, List<Row>>();
        var remaining = new Dictionary<Row, int>();
        string? writtenTooLate = null;
        foreach (var (table, fields) in _required)
        {
            foreach (var row in data.EntityData[table])
            {
                token.ThrowIfCancellationRequested();
                foreach (var (field, parent) in RequiredLinks(row, fields))
                {
                    if (LeavesOwnerOut(field, parent) || IsMappedUser(parent, orDefault: true)) continue;
                    var from = new Row(table.ToLowerInvariant(), row.Id);
                    var to = new Row(parent.LogicalName.ToLowerInvariant(), parent.Id);
                    if (from.Table != to.Table && _order[to.Table] >= _order[from.Table])
                        writtenTooLate ??= $"{table}.{field} is required by the target, but the {to.Table} records it names are not written before {table}.";
                    if (!dependents.TryGetValue(to, out var children))
                        dependents[to] = children = new List<Row>();
                    children.Add(from);
                    remaining.TryAdd(to, 0);
                    remaining[from] = remaining.GetValueOrDefault(from) + 1;
                }
            }
        }
        var ready = new Queue<Row>(remaining.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        while (ready.TryDequeue(out var current))
        {
            token.ThrowIfCancellationRequested();
            remaining.Remove(current);
            if (!dependents.TryGetValue(current, out var children)) continue;
            foreach (var child in children)
            {
                if (child.Table == current.Table)
                {
                    if (!_levels.TryGetValue(child.Table, out var levels))
                        _levels[child.Table] = levels = new Dictionary<Guid, int>();
                    levels[child.Id] = Math.Max(levels.GetValueOrDefault(child.Id), levels.GetValueOrDefault(current.Id) + 1);
                }
                if (--remaining[child] == 0) ready.Enqueue(child);
            }
        }
        if (remaining.Count > 0)
            throw new ImportRefusedException("RequiredLookupCycle",
                $"Records refer to each other in a cycle through {DescribeCycle(data, remaining)}, which the target requires. " +
                "No order can write them. Nothing was written. Change one of the references in the data, then import again.");
        if (writtenTooLate != null)
            throw new ImportRefusedException("RequiredLookupOrder",
                writtenTooLate + " Nothing was written. Change the references in the data, or in the SDK supply a plan that writes the referenced table first.");
        foreach (var table in _levels.Keys)
            if (data.EntityData[table].Count != _rows[table].Count)
                throw new ImportRefusedException("AmbiguousRequiredParent",
                    $"Table {table} has records that must be written after other {table} records, and some of its IDs occur more than once, so their order is ambiguous. Nothing was written.");
    }

    private IEnumerable<(string Field, EntityReference Parent)> RequiredLinks(Entity row, HashSet<string> fields)
    {
        foreach (var field in fields)
            if (row.Attributes.TryGetValue(field, out var value) && value is EntityReference parent && IsScheduled(parent))
                yield return (field, parent);
    }

    // Only on refusal, trace one actual cycle. Records waiting on it can also remain in the queue.
    private string DescribeCycle(MigrationData data, Dictionary<Row, int> remaining)
    {
        var links = new Dictionary<Row, (Row Parent, string Field)>();
        foreach (var (table, required) in _required)
        {
            foreach (var row in data.EntityData[table])
            {
                var source = new Row(table.ToLowerInvariant(), row.Id);
                if (!remaining.ContainsKey(source)) continue;
                foreach (var (field, lookup) in RequiredLinks(row, required))
                {
                    var parent = new Row(lookup.LogicalName.ToLowerInvariant(), lookup.Id);
                    if (LeavesOwnerOut(field, lookup) || IsMappedUser(lookup, orDefault: true) || !remaining.ContainsKey(parent)) continue;
                    links.TryAdd(source, (parent, $"{table}.{field}"));
                    break;
                }
            }
        }

        // Every remaining record has a remaining parent. Discard the path leading to the first repeat.
        var current = remaining.Keys.First();
        var seen = new Dictionary<Row, int>();
        var fields = new List<string>();
        while (seen.TryAdd(current, fields.Count))
        {
            var link = links[current];
            fields.Add(link.Field);
            current = link.Parent;
        }
        return string.Join(", ", fields.Skip(seen[current]).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The table's records in the order they must be written when a required lookup names a record of the same
    /// table, one group per parent level, or null when they can be written together.
    /// </summary>
    internal IReadOnlyList<IReadOnlyList<Entity>>? OrderedGroups(string table, IReadOnlyList<Entity> records)
    {
        if (!_levels.TryGetValue(table, out var levels)) return null;
        return records.GroupBy(row => levels.GetValueOrDefault(row.Id))
            .OrderBy(group => group.Key).Select(group => (IReadOnlyList<Entity>)group.ToArray()).ToArray();
    }

    private readonly record struct Row(string Table, Guid Id);

    private bool IsScheduled(EntityReference target) =>
        _rows.TryGetValue(target.LogicalName, out var ids) && ids.Contains(target.Id);

    /// <summary>True when Dataverse needs this lookup in the write that creates the record.</summary>
    internal bool IsRequired(string table, string field) =>
        _required.TryGetValue(table, out var fields) && fields.Contains(field);

    /// <summary>
    /// True when a value in a deferred column waits: it names a record this import writes later, or in the same
    /// table. Every other value belongs to the first write, including a user that has its own mapping. The answer
    /// never changes during an import.
    /// </summary>
    internal bool Defers(string table, string field, EntityReference target) =>
        !IsRequired(table, field) && IsScheduled(target) && !LeavesOwnerOut(field, target) && !IsMappedUser(target, orDefault: false) &&
        _order.TryGetValue(table, out var own) && _order[target.LogicalName] >= own;

    /// <summary>
    /// Records a value left out of a record's first write, as it is after the record's transformers have run. The
    /// deferred phase sets exactly these values, so the two phases cannot disagree.
    /// </summary>
    internal void HoldBack(Entity source, string field, EntityReference value) =>
        _heldBack.GetOrAdd(source, _ => new Dictionary<string, EntityReference>(StringComparer.OrdinalIgnoreCase))[field] = value;

    /// <summary>The value held back for a record of the data, or null.</summary>
    internal EntityReference? HeldBack(Entity source, string field) =>
        _heldBack.TryGetValue(source, out var values) && values.TryGetValue(field, out var value) ? value : null;

    /// <summary>
    /// What to do with a value that waited. The update that sets it is always an Update, whatever the import's mode.
    /// </summary>
    internal DeferredWrite HowToSet(string table, string field)
    {
        if (_notSent(field)) return DeferredWrite.LeftOut;
        if (_canWrite(table, field, ImportMode.Update)) return DeferredWrite.Update;
        var mode = _context.Data.Schema.GetEntity(table)?.ImportMode ?? _context.Options.Mode;
        return _canWrite(table, field, mode) ? DeferredWrite.CreateOnly : DeferredWrite.LeftOut;
    }

    /// <summary>The reference to send for a record this import did not try to write.</summary>
    internal EntityReference ForUnwritten(EntityReference target) =>
        _mapUser(target) ?? new EntityReference(target.LogicalName, target.Id);

    /// <summary>
    /// True for an owner who is not in the user mapping, when the importing user is the default. No write carries that
    /// owner: Dataverse gives a new record to the user that writes it, and an existing record keeps its owner (#2061).
    /// </summary>
    internal bool LeavesOwnerOut(string field, EntityReference target) =>
        field.Equals("ownerid", StringComparison.OrdinalIgnoreCase) &&
        target.LogicalName.Equals(EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase) &&
        _context.Options.UserMappings?.FallsBackToImporter(target.Id) == true;

    /// <summary>
    /// True for a user who is not in the user mapping, when the importing user is the default and known. No write
    /// carries that user, unless this import wrote it, which the caller checks first (#2603): an existing record
    /// keeps its value, and Dataverse decides about a new record (#2521). Without
    /// <see cref="ImportOptions.CurrentUserId"/>, as in data copy, the source user is sent, except for an owner.
    /// </summary>
    internal bool LeavesUserOut(EntityReference target) =>
        target.LogicalName.Equals(EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase) &&
        _context.Options.CurrentUserId.HasValue && _context.Options.UserMappings?.FallsBackToImporter(target.Id) == true;

    // A user's own mapping always applies. The default user stands in only for a user this import does not write.
    private bool IsMappedUser(EntityReference target, bool orDefault) =>
        target.LogicalName.Equals(EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase) &&
        _context.Options.UserMappings is { } users &&
        (users.Mappings.ContainsKey(target.Id) || users.IdentityConflicts.ContainsKey(target.Id) ||
         (orDefault && (users.DefaultUserId.HasValue ||
             (users.UseCurrentUserAsDefault && _context.Options.CurrentUserId.HasValue))));
}

/// <summary>How a lookup value that waited for its record can be set.</summary>
internal enum DeferredWrite
{
    /// <summary>By the deferred update.</summary>
    Update,

    /// <summary>Not at all: the target accepts the column only when the record is created.</summary>
    CreateOnly,

    /// <summary>The import leaves this column out of every write.</summary>
    LeftOut
}
