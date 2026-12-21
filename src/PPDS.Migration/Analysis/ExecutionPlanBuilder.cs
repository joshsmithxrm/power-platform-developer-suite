using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using PPDS.Migration.Models;

namespace PPDS.Migration.Analysis
{
    /// <summary>
    /// Builds execution plans with deferred field identification.
    /// </summary>
    public class ExecutionPlanBuilder : IExecutionPlanBuilder
    {
        private readonly ILogger<ExecutionPlanBuilder>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ExecutionPlanBuilder"/> class.
        /// </summary>
        public ExecutionPlanBuilder()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ExecutionPlanBuilder"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        public ExecutionPlanBuilder(ILogger<ExecutionPlanBuilder> logger)
        {
            _logger = logger;
        }

        /// <inheritdoc />
        public ExecutionPlan Build(DependencyGraph graph, MigrationSchema schema)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (schema == null) throw new ArgumentNullException(nameof(schema));

            _logger?.LogInformation("Building execution plan for {TierCount} tiers", graph.TierCount);

            // Build import tiers
            var tiers = new List<ImportTier>();
            var entityTierMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < graph.Tiers.Count; i++)
            {
                var tierEntities = graph.Tiers[i];
                var hasCircular = graph.CircularReferences.Any(cr =>
                    cr.Entities.Any(e => tierEntities.Contains(e, StringComparer.OrdinalIgnoreCase)));

                tiers.Add(new ImportTier
                {
                    TierNumber = i,
                    Entities = tierEntities.ToList(),
                    HasCircularReferences = hasCircular,
                    RequiresWait = true
                });

                foreach (var entity in tierEntities)
                {
                    entityTierMap[entity] = i;
                }
            }

            // Only optional single-reference fields are candidates for deferral. The importer checks
            // each actual target, including self and polymorphic references, before the first write.
            var deferredFields = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var entitySchema in schema.Entities)
            {
                if (!entityTierMap.TryGetValue(entitySchema.LogicalName, out var entityTier))
                {
                    continue;
                }

                var deferred = new List<string>();

                foreach (var field in entitySchema.Fields)
                {
                    // A partylist value is a collection of activity parties, which the deferred phase does not
                    // write; it stays in the first write.
                    if (!field.IsLookup || field.IsRequired || string.IsNullOrEmpty(field.LookupEntity) ||
                        field.Type.Equals("partylist", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var notYetWritten = field.LookupEntity.Split('|')
                        .Select(t => t.Trim())
                        .Where(t => entityTierMap.TryGetValue(t, out var targetTier) && targetTier >= entityTier)
                        .ToList();

                    if (notYetWritten.Count > 0)
                    {
                        deferred.Add(field.LogicalName);
                        _logger?.LogDebug("Deferring {Entity}.{Field} -> {Targets}",
                            entitySchema.LogicalName, field.LogicalName, string.Join("|", notYetWritten));
                    }
                }

                if (deferred.Count > 0)
                {
                    deferredFields[entitySchema.LogicalName] = deferred;
                }
            }

            // Identify M2M relationships
            var m2mRelationships = schema.GetAllManyToManyRelationships().ToList();

            _logger?.LogInformation("Built plan with {Tiers} tiers, {DeferredCount} deferred fields, {M2MCount} M2M relationships",
                tiers.Count, deferredFields.Sum(d => d.Value.Count), m2mRelationships.Count);

            return new ExecutionPlan
            {
                Tiers = tiers,
                DeferredFields = deferredFields,
                ManyToManyRelationships = m2mRelationships
            };
        }
    }
}
