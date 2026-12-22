using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Constants;
using PPDS.Migration.Import.Handlers;
using PPDS.Migration.Models;
using PPDS.Internal;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Verifies decisions in a generated user mapping before disabling plugins or writing any tier.
    /// An unrelated conflict in the directory does not block an import.
    /// </summary>
    internal static class IdentityConflictGuard
    {
        internal static async Task<ImportOptions> ResolveAsync(
            MigrationData data, ExecutionPlan plan, ImportOptions options, FieldMetadataCollection metadata,
            ISchemaValidator validator, IReadOnlyList<IRecordFilter> filters,
            IDataverseConnectionPool pool, CancellationToken cancellationToken)
        {
            var users = options.UserMappings!;
            var needsImporter = false;
            RejectConflictedRelationships(data, users);
            foreach (var name in plan.Tiers.SelectMany(tier => tier.Entities))
            {
                if (!data.EntityData.TryGetValue(name, out var records) || records.Count == 0)
                {
                    continue;
                }

                var schema = data.Schema.Entities.FirstOrDefault(e => e.LogicalName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (schema?.ImportMode == ImportMode.Skip || filters.OfType<ActivityPointerHandler>().Any(f => f.CanHandle(name)))
                {
                    continue;
                }

                // Share only deterministic exclusions. Stateful filters depend on earlier writes.
                var filterUsers = filters.OfType<SystemUserHandler>().Any(f => f.CanHandle(name));
                var mode = schema?.ImportMode ?? options.Mode;
                var fields = metadata.GetFieldsForEntity(name);
                foreach (var record in records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (filterUsers && SystemUserHandler.IsExcluded(record))
                    {
                        continue;
                    }

                    foreach (var field in record.Attributes)
                    {
                        if (field.Value is EntityCollection parties)
                        {
                            RejectConflictedParties(parties, users);
                        }

                        if (field.Value is not EntityReference user || !IsSystemUserReference(user.LogicalName) ||
                            !users.IdentityConflicts.TryGetValue(user.Id, out var acknowledged))
                        {
                            continue;
                        }

                        var mapped = users.Mappings.TryGetValue(user.Id, out var mapping);
                        if (mapped == acknowledged || (mapped && mapping!.TargetUserId == Guid.Empty))
                        {
                            throw new InvalidOperationException(
                                $"Identity conflict for source user {user.Id} in {name}.{field.Key}. " +
                                "Add one explicit mapping or set useCurrentUser=\"true\" on that user's identityConflict entry.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
                        }

                        // These paths bypass reference mapping. Never silently drop
                        // an explicitly chosen owner and let the server select one.
                        // A user with a decision is never held back for the deferred phase.
                        if (field.Key.Equals("ownerid", StringComparison.OrdinalIgnoreCase) &&
                            (options.StripOwnerFields || !validator.ShouldIncludeField(field.Key, mode, fields, out _)))
                        {
                            throw new InvalidOperationException(
                                $"Cannot apply the identity decision for user {user.Id} to stripped or unwritable field {name}.{field.Key}.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
                        }

                        needsImporter |= acknowledged;
                    }
                }
            }

            if (!needsImporter)
            {
                return options;
            }

            if (pool.SourceCount != 1)
            {
                throw new InvalidOperationException("Use an explicit identity mapping or a single target profile to acknowledge the importing user.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
            }

            // An SDK caller may have cached the identity of an earlier connection.
            // Acknowledgement applies only to the verified user for this single target.
            var reply = await pool.ExecuteAsync(new Microsoft.Crm.Sdk.Messages.WhoAmIRequest(),
                cancellationToken).ConfigureAwait(false);
            if (reply is not Microsoft.Crm.Sdk.Messages.WhoAmIResponse response ||
                !response.Results.TryGetValue("UserId", out var value) || value is not Guid current ||
                current == Guid.Empty || (options.CurrentUserId.HasValue && options.CurrentUserId != current))
            {
                throw new InvalidOperationException("The importing user could not be verified. Provide an explicit user mapping.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
            }

            return options.WithAcknowledgedUser(current);
        }

        // The relationship processor uses record IDs, not the user reference mapping.
        // A fallback decision must never transfer role or team membership.
        private static void RejectConflictedRelationships(MigrationData data, UserMappingCollection users)
        {
            foreach (var group in data.RelationshipData)
            {
                foreach (var link in group.Value)
                {
                    if (link.TargetIds.Count == 0)
                    {
                        continue;
                    }

                    var sourceConflict = IsSystemUserReference(group.Key) &&
                        users.IdentityConflicts.ContainsKey(link.SourceId);
                    var targetConflict = IsSystemUserReference(link.TargetEntityName) &&
                        link.TargetIds.Any(users.IdentityConflicts.ContainsKey);
                    if (sourceConflict || targetConflict)
                    {
                        throw new InvalidOperationException(
                            "Cannot use an identity conflict decision for many-to-many user relationships. Review and migrate these associations separately.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
                    }
                }
            }
        }

        private static void RejectConflictedParties(EntityCollection parties, UserMappingCollection users)
        {
            foreach (var party in parties.Entities)
            {
                foreach (var reference in party.Attributes.Values.OfType<EntityReference>())
                {
                    if (IsSystemUserReference(reference.LogicalName) && users.IdentityConflicts.ContainsKey(reference.Id))
                    {
                        throw new InvalidOperationException($"Cannot apply an identity conflict decision to nested user {reference.Id}.") { Data = { [ErrorCodeData.Key] = "Validation.InvalidValue" } };
                    }
                }
            }
        }

        private static bool IsSystemUserReference(string name)
            => string.Equals(name, EntityNames.SystemUser, StringComparison.OrdinalIgnoreCase);
    }
}
