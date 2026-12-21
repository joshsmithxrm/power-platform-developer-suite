using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Xrm.Sdk;
using PPDS.Migration.Models;

namespace PPDS.Migration.Import;

/// <summary>Plan from concrete rows before dispatch. Membership can justify waiting, never writing.</summary>
internal sealed class LookupSchedule
{
    private readonly Dictionary<string, int> _order = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<Guid>> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _required = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _schemaless = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(Row, string Field), byte> _firstWrite = new();
    private readonly Dictionary<string, Dictionary<Guid, int>> _levels = new(StringComparer.OrdinalIgnoreCase);

    internal static MigrationSchema? ApplyTargetRequirements(MigrationSchema schema, FieldMetadataCollection metadata)
    {
        bool Added(EntitySchema table, FieldSchema field) => field.IsLookup && !field.IsRequired &&
            metadata.TryGetFieldValidity(table.LogicalName, field.LogicalName, out var info) && info.IsRequired;
        if (!schema.Entities.Any(t => t.Fields.Any(f => Added(t, f)))) return null;
        return new MigrationSchema
        {
            Version = schema.Version, GeneratedAt = schema.GeneratedAt,
            Entities = schema.Entities.Select(t => t.WithFields(t.Fields
                .Select(f => Added(t, f) ? f.AsRequired() : f).ToArray())).ToArray()
        };
    }

    internal LookupSchedule(ImportContext context, CancellationToken token)
    {
        var data = context.Data;
        for (var position = 0; position < context.Plan.Tiers.Count; position++)
            foreach (var table in context.Plan.Tiers[position].Entities)
                _order[table] = position;

        foreach (var table in data.Schema.Entities)
        {
            var name = table.LogicalName;
            if (table.ImportMode == ImportMode.Skip || !_order.ContainsKey(name))
                continue;
            var required = table.Fields.Where(f => f.IsRequired).Select(f => f.LogicalName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var field in context.TargetFieldMetadata.GetFieldsForEntity(name))
                if (field.Value.IsRequired) required.Add(field.Key);
            _required[name] = required;
            if (table.Fields.Count == 0) _schemaless.Add(name);
        }

        if (context.Plan.DeferredFieldCount == 0 && !_required.Values.Any(fields => fields.Count != 0))
            return;
        foreach (var table in _required.Keys)
        {
            var ids = _rows[table] = new HashSet<Guid>();
            foreach (var row in data.EntityData[table])
            {
                token.ThrowIfCancellationRequested();
                ids.Add(row.Id);
            }
        }

        // Reject only concrete cycles of required links. A polymorphic lookup might instead
        // name a different table, or a row outside this import. No recursive stack on long chains.
        var dependents = new Dictionary<Row, List<Row>>();
        var remaining = new Dictionary<Row, int>();
        var invalidOrder = false;
        foreach (var (table, fields) in _required)
        {
            if (fields.Count == 0) continue;
            foreach (var row in data.EntityData[table])
            {
                token.ThrowIfCancellationRequested();
                foreach (var (field, value) in row.Attributes)
                {
                    if (value is not EntityReference parent || !fields.Contains(field) ||
                        !IsScheduled(parent)) continue;
                    var from = new Row(table.ToLowerInvariant(), row.Id);
                    var to = new Row(parent.LogicalName.ToLowerInvariant(), parent.Id);
                    if (from.Table != to.Table && _order[to.Table] >= _order[from.Table])
                        invalidOrder = true;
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
            if (dependents.TryGetValue(current, out var children))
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
                $"A required lookup cycle involving {DescribeCycle(data, remaining, token)} prevents a safe first write. " +
                "Resolve the references before importing.");
        if (invalidOrder)
            throw new ImportRefusedException("RequiredLookupOrder",
                "The plan must schedule each required parent table before its dependent table.");
        foreach (var table in _levels.Keys)
            if (data.EntityData[table].Count != _rows[table].Count)
                throw new ImportRefusedException("AmbiguousRequiredParent",
                    $"Duplicate {table} IDs make required parent order ambiguous.");
    }

    // Only on refusal, trace one actual cycle. Rows waiting on it can also remain in the queue.
    private string DescribeCycle(MigrationData data, Dictionary<Row, int> remaining, CancellationToken token)
    {
        var links = new Dictionary<Row, (Row Parent, string Field)>();
        foreach (var (table, required) in _required)
        {
            if (required.Count == 0) continue;
            foreach (var row in data.EntityData[table])
            {
                token.ThrowIfCancellationRequested();
                var source = new Row(table.ToLowerInvariant(), row.Id);
                if (!remaining.ContainsKey(source)) continue;
                foreach (var (field, value) in row.Attributes)
                {
                    if (value is not EntityReference lookup || !required.Contains(field)) continue;
                    var parent = new Row(lookup.LogicalName.ToLowerInvariant(), lookup.Id);
                    if (remaining.ContainsKey(parent))
                    {
                        links.TryAdd(source, (parent, $"{table}.{field}"));
                        break;
                    }
                }
            }
        }

        // Every remaining row has a remaining parent. Discard the path leading to the first repeat.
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

    internal IEnumerable<IReadOnlyList<Entity>>? OrderedGroups(string table, IReadOnlyList<Entity> records)
    {
        if (!_levels.TryGetValue(table, out var levels)) return null;
        return records.GroupBy(row => levels.GetValueOrDefault(row.Id))
            .OrderBy(group => group.Key).Select(group => (IReadOnlyList<Entity>)group.ToArray());
    }

    private readonly record struct Row(string Table, Guid Id);

    private bool IsScheduled(EntityReference target) =>
        _rows.TryGetValue(target.LogicalName, out var ids) && ids.Contains(target.Id);

    internal bool IsRequired(string table, string field) =>
        _required.TryGetValue(table, out var fields) && fields.Contains(field);

    internal bool Defer(ImportContext context, Entity row, string field, EntityReference target)
    {
        var table = row.LogicalName;
        if (!IsRequired(table, field))
        {
            if (IsScheduled(target) && _order[target.LogicalName] >= _order[table]) return true;
            // A caller can explicitly schedule a second phase without supplying a field schema.
            // Retain that contract for unresolved references. The second phase still requires proof.
            if (_schemaless.Contains(table) && !context.TryGetReferenceId(target.LogicalName, target.Id, out _))
                return true;
        }

        // Record the routing choice at dispatch. Rechecking after later writes could change the answer.
        _firstWrite.TryAdd((new Row(table.ToLowerInvariant(), row.Id), field.ToLowerInvariant()), 0);
        return false;
    }

    internal bool HandledFirst(string table, Guid id, string field) =>
        _firstWrite.ContainsKey((new Row(table.ToLowerInvariant(), id), field.ToLowerInvariant()));
}
