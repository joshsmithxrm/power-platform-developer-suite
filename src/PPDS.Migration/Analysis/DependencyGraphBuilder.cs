using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using PPDS.Migration.Models;

namespace PPDS.Migration.Analysis
{
    /// <summary>
    /// Builds entity dependency graphs using Tarjan's algorithm for cycle detection.
    /// </summary>
    public class DependencyGraphBuilder : IDependencyGraphBuilder
    {
        private readonly ILogger<DependencyGraphBuilder>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="DependencyGraphBuilder"/> class.
        /// </summary>
        public DependencyGraphBuilder()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DependencyGraphBuilder"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        public DependencyGraphBuilder(ILogger<DependencyGraphBuilder> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public DependencyGraph Build(MigrationSchema schema)
        {
            if (schema == null)
            {
                throw new ArgumentNullException(nameof(schema));
            }

            _logger?.LogInformation("Building dependency graph for {Count} entities", schema.Entities.Count);

            // Build entity nodes
            var entityNodes = schema.Entities
                .Select(e => new EntityNode
                {
                    LogicalName = e.LogicalName,
                    DisplayName = e.DisplayName
                })
                .ToList();

            // Build entity name set for validation
            var entitySet = new HashSet<string>(
                schema.Entities.Select(e => e.LogicalName),
                StringComparer.OrdinalIgnoreCase);

            // Build dependency edges
            var edges = new List<DependencyEdge>();

            foreach (var entity in schema.Entities)
            {
                foreach (var field in entity.Fields)
                {
                    if (!field.IsLookup || string.IsNullOrEmpty(field.LookupEntity))
                    {
                        continue;
                    }

                    // Handle polymorphic lookups (e.g., "account|contact")
                    var targetEntities = field.LookupEntity.Split('|')
                        .Select(t => t.Trim())
                        .Where(trimmedTarget =>
                        {
                            if (!entitySet.Contains(trimmedTarget))
                            {
                                _logger?.LogDebug("Ignoring lookup {Entity}.{Field} -> {Target} (not in schema)",
                                    entity.LogicalName, field.LogicalName, trimmedTarget);
                                return false;
                            }
                            return true;
                        })
                        .Select(trimmedTarget => new DependencyEdge
                        {
                            FromEntity = entity.LogicalName,
                            ToEntity = trimmedTarget,
                            FieldName = field.LogicalName,
                            Type = field.Type.ToLowerInvariant() switch
                            {
                                "owner" => DependencyType.Owner,
                                "customer" => DependencyType.Customer,
                                _ => DependencyType.Lookup
                            }
                        });

                    edges.AddRange(targetEntities);
                }
            }

            _logger?.LogInformation("Found {Count} dependencies", edges.Count);

            // Detect self-referential loops (entity references itself) - these are not detected
            // by Tarjan's algorithm because SCCs of size 1 are filtered out.
            // Self-referential lookups must be deferred to a second pass.
            var selfReferences = edges
                .Where(e => e.FromEntity.Equals(e.ToEntity, StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.FromEntity, StringComparer.OrdinalIgnoreCase)
                .Select(g => new CircularReference
                {
                    Entities = new List<string> { g.Key },
                    Edges = g.ToList()
                })
                .ToList();

            if (selfReferences.Count > 0)
            {
                _logger?.LogInformation("Detected {Count} self-referential entities", selfReferences.Count);
            }

            // Find circular references using Tarjan's algorithm (for multi-entity cycles)
            var multiEntityCycles = FindCircularReferences(entitySet, edges);

            // Combine self-references with multi-entity cycles for reporting
            var circularReferences = new List<CircularReference>(multiEntityCycles);
            circularReferences.AddRange(selfReferences);

            if (circularReferences.Count > 0)
            {
                _logger?.LogInformation("Detected {Count} circular reference groups (including self-references)", circularReferences.Count);
            }

            // Build tiers using topological sort. Only multi-entity cycles are condensed: a self-reference does not
            // affect the order between tables, and a table that refers to itself may also belong to a multi-entity
            // cycle, so condensing it a second time would place it in two groups (and in two tiers).
            // A partylist column is never deferred (ExecutionPlanBuilder), which constrains the order inside a cycle.
            var partylistFields = new HashSet<string>(
                schema.Entities.SelectMany(e => e.Fields
                    .Where(f => f.Type.Equals("partylist", StringComparison.OrdinalIgnoreCase))
                    .Select(f => PartylistKey(e.LogicalName, f.LogicalName))),
                StringComparer.OrdinalIgnoreCase);
            var tiers = BuildTiers(entitySet, edges, multiEntityCycles, partylistFields);

            // Assign tier numbers to nodes
            for (var tierIndex = 0; tierIndex < tiers.Count; tierIndex++)
            {
                foreach (var entityName in tiers[tierIndex])
                {
                    var node = entityNodes.FirstOrDefault(n =>
                        n.LogicalName.Equals(entityName, StringComparison.OrdinalIgnoreCase));
                    if (node != null)
                    {
                        node.TierNumber = tierIndex;
                    }
                }
            }

            return new DependencyGraph
            {
                Entities = entityNodes,
                Dependencies = edges,
                CircularReferences = circularReferences,
                Tiers = tiers
            };
        }

        private List<CircularReference> FindCircularReferences(
            HashSet<string> entities,
            List<DependencyEdge> edges)
        {
            // Build adjacency list
            var adjacency = new Dictionary<string, List<DependencyEdge>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entity in entities)
            {
                adjacency[entity] = new List<DependencyEdge>();
            }
            foreach (var edge in edges)
            {
                if (adjacency.TryGetValue(edge.FromEntity, out var edgeList))
                {
                    edgeList.Add(edge);
                }
            }

            // Tarjan's algorithm for strongly connected components
            var index = 0;
            var stack = new Stack<string>();
            var onStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var lowLinks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var sccs = new List<List<string>>();

            void StrongConnect(string v)
            {
                indices[v] = index;
                lowLinks[v] = index;
                index++;
                stack.Push(v);
                onStack.Add(v);

                foreach (var edge in adjacency[v])
                {
                    var w = edge.ToEntity;
                    if (!indices.TryGetValue(w, out var wIndex))
                    {
                        StrongConnect(w);
                        lowLinks[v] = Math.Min(lowLinks[v], lowLinks[w]);
                    }
                    else if (onStack.Contains(w))
                    {
                        lowLinks[v] = Math.Min(lowLinks[v], wIndex);
                    }
                }

                if (lowLinks[v] == indices[v])
                {
                    var scc = new List<string>();
                    string w;
                    do
                    {
                        w = stack.Pop();
                        onStack.Remove(w);
                        scc.Add(w);
                    } while (!w.Equals(v, StringComparison.OrdinalIgnoreCase));

                    if (scc.Count > 1)
                    {
                        sccs.Add(scc);
                    }
                }
            }

            foreach (var entity in entities)
            {
                if (!indices.ContainsKey(entity))
                {
                    StrongConnect(entity);
                }
            }

            // Convert SCCs to CircularReference objects
            return sccs.Select(scc =>
            {
                var sccSet = new HashSet<string>(scc, StringComparer.OrdinalIgnoreCase);
                var sccEdges = edges
                    .Where(e => sccSet.Contains(e.FromEntity) && sccSet.Contains(e.ToEntity))
                    .ToList();

                return new CircularReference
                {
                    Entities = scc,
                    Edges = sccEdges
                };
            }).ToList();
        }

        private List<IReadOnlyList<string>> BuildTiers(
            HashSet<string> entities,
            List<DependencyEdge> edges,
            List<CircularReference> circularReferences,
            HashSet<string> partylistFields)
        {
            // Create SCC to entity mapping
            var entityToScc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < circularReferences.Count; i++)
            {
                foreach (var entity in circularReferences[i].Entities)
                {
                    entityToScc[entity] = i;
                }
            }

            // Condense graph: treat each SCC as a single node
            var condensedNodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entity in entities)
            {
                if (entityToScc.TryGetValue(entity, out var sccId))
                {
                    condensedNodes.Add($"__SCC_{sccId}__");
                }
                else
                {
                    condensedNodes.Add(entity);
                }
            }

            // Build condensed edges
            var condensedEdges = new HashSet<(string, string)>();
            foreach (var edge in edges)
            {
                var from = entityToScc.TryGetValue(edge.FromEntity, out var fromScc)
                    ? $"__SCC_{fromScc}__"
                    : edge.FromEntity;
                var to = entityToScc.TryGetValue(edge.ToEntity, out var toScc)
                    ? $"__SCC_{toScc}__"
                    : edge.ToEntity;

                if (!from.Equals(to, StringComparison.OrdinalIgnoreCase))
                {
                    condensedEdges.Add((from, to));
                }
            }

            // Calculate dependency counts for condensed graph
            // Edges are (from=dependent, to=dependency), meaning "from depends on to"
            // We count how many dependencies each node has (edges FROM it)
            // Nodes with zero dependencies (no edges FROM them) are processed first
            var dependencyCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in condensedNodes)
            {
                dependencyCount[node] = 0;
            }
            foreach (var (from, _) in condensedEdges)
            {
                dependencyCount[from]++;
            }

            // Kahn's algorithm for topological sort (processing dependencies before dependents)
            var tiers = new List<IReadOnlyList<string>>();
            var remaining = new HashSet<string>(condensedNodes, StringComparer.OrdinalIgnoreCase);

            while (remaining.Count > 0)
            {
                // Find all nodes with zero dependencies (no unprocessed prerequisites)
                var tier = remaining.Where(n => dependencyCount[n] == 0).ToList();

                if (tier.Count == 0)
                {
                    // The condensed graph of strongly connected components has no cycle, so this cannot happen.
                    // Fail rather than plan the remaining tables in one tier, which would write records before
                    // the records they refer to.
                    throw new InvalidOperationException(
                        $"Could not order {remaining.Count} table group(s) for import: the dependency graph still has a cycle after cycles were grouped.");
                }

                // Expand SCCs back to entities. The tables of a cycle go into successive tiers, one table of each
                // cycle per tier, so that a lookup to a table written earlier in the cycle is set in the first write
                // and only lookups to a table written later (or to the same table) are deferred.
                var expandedTier = new List<string>();
                var cycleOrders = new List<List<string>>();
                foreach (var node in tier)
                {
                    if (node.StartsWith("__SCC_", StringComparison.Ordinal))
                    {
                        var sccId = int.Parse(node.Substring(6, node.Length - 8));
                        cycleOrders.Add(OrderCycleMembers(circularReferences[sccId], edges, partylistFields));
                    }
                    else
                    {
                        expandedTier.Add(node);
                    }
                }

                var depth = cycleOrders.Count == 0 ? 1 : cycleOrders.Max(c => c.Count);
                for (var position = 0; position < depth; position++)
                {
                    var subTier = position == 0 ? expandedTier : new List<string>();
                    foreach (var order in cycleOrders)
                    {
                        if (position < order.Count)
                        {
                            subTier.Add(order[position]);
                        }
                    }

                    tiers.Add(subTier);
                }

                // Update dependency counts: when we process a dependency, its dependents have one less unmet dependency
                foreach (var node in tier)
                {
                    remaining.Remove(node);
                    foreach (var (from, to) in condensedEdges)
                    {
                        // When we process 'to' (the dependency), decrement count for 'from' (the dependent)
                        if (to.Equals(node, StringComparison.OrdinalIgnoreCase))
                        {
                            dependencyCount[from]--;
                        }
                    }
                }
            }

            _logger?.LogInformation("Built {Count} tiers", tiers.Count);

            return tiers;
        }

        /// <summary>
        /// Orders the tables of a cycle for writing: tables with fewer lookup columns to other tables of the cycle
        /// first (each such column of an earlier table is deferred), then by name for a stable order. A partylist
        /// column is never deferred, so a table whose partylist names another table of the cycle comes after that
        /// table, whatever the counts and names (unless partylists alone form a cycle, which no order satisfies).
        /// </summary>
        private static List<string> OrderCycleMembers(
            CircularReference cycle, List<DependencyEdge> edges, HashSet<string> partylistFields)
        {
            var members = new HashSet<string>(cycle.Entities, StringComparer.OrdinalIgnoreCase);
            var lookupCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var partylistTargets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entity in cycle.Entities)
            {
                var toOthers = edges
                    .Where(e => e.FromEntity.Equals(entity, StringComparison.OrdinalIgnoreCase)
                                && !e.ToEntity.Equals(entity, StringComparison.OrdinalIgnoreCase)
                                && members.Contains(e.ToEntity))
                    .ToList();
                lookupCounts[entity] = toOthers
                    .Select(e => e.FieldName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                partylistTargets[entity] = new HashSet<string>(
                    toOthers.Where(e => partylistFields.Contains(PartylistKey(e.FromEntity, e.FieldName)))
                        .Select(e => e.ToEntity),
                    StringComparer.OrdinalIgnoreCase);
            }

            var remaining = cycle.Entities
                .OrderBy(e => lookupCounts[e])
                .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var ordered = new List<string>();
            var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (remaining.Count > 0)
            {
                var next = remaining.FirstOrDefault(e => partylistTargets[e].All(placed.Contains)) ?? remaining[0];
                remaining.Remove(next);
                ordered.Add(next);
                placed.Add(next);
            }

            return ordered;
        }

        private static string PartylistKey(string entity, string field) => $"{entity}\u0000{field}";
    }
}
