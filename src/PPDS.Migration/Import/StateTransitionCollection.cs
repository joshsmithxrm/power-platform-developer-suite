using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Thread-safe collection of state transitions to apply after record import.
    /// </summary>
    internal class StateTransitionCollection
    {
        private readonly ConcurrentDictionary<string, ConcurrentBag<StateTransitionData>> _transitions
            = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Adds a state transition for a record.
        /// </summary>
        /// <param name="entityName">The entity logical name.</param>
        /// <param name="recordId">The record ID.</param>
        /// <param name="data">The state transition data.</param>
        public void Add(string entityName, Guid recordId, StateTransitionData data)
        {
            ArgumentNullException.ThrowIfNull(data);
            var bag = _transitions.GetOrAdd(entityName, _ => new ConcurrentBag<StateTransitionData>());
            bag.Add(data);
        }

        /// <summary>
        /// Gets all transitions for a given entity, each parent before its children.
        /// </summary>
        /// <param name="entityName">The entity logical name.</param>
        /// <returns>A read-only list of transitions, or an empty list if none exist.</returns>
        public IReadOnlyList<StateTransitionData> GetTransitions(string entityName)
        {
            if (_transitions.TryGetValue(entityName, out var bag))
            {
                return ParentsFirst(bag.ToList());
            }
            return Array.Empty<StateTransitionData>();
        }

        private static List<StateTransitionData> ParentsFirst(List<StateTransitionData> transitions)
        {
            if (transitions.All(t => t.ParentRecordId == null))
                return transitions;

            var parents = new Dictionary<Guid, Guid?>();
            foreach (var transition in transitions)
                parents.TryAdd(transition.RecordId, transition.ParentRecordId);

            int Depth(StateTransitionData transition)
            {
                var depth = 0;
                // The bound ends the walk if records name each other as parent.
                for (var parent = transition.ParentRecordId;
                     parent is { } id && depth < parents.Count && parents.TryGetValue(id, out var next);
                     parent = next)
                    depth++;
                return depth;
            }

            return transitions.OrderBy(Depth).ToList();
        }

        /// <summary>
        /// Gets all entity names that have transitions.
        /// </summary>
        public IEnumerable<string> GetEntityNames() => _transitions.Keys;

        /// <summary>
        /// Gets the total number of transitions across all entities.
        /// </summary>
        public int Count
        {
            get
            {
                var total = 0;
                foreach (var bag in _transitions.Values)
                {
                    total += bag.Count;
                }
                return total;
            }
        }
    }
}
