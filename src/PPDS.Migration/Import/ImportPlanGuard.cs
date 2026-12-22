using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Metadata.Query;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Models;

namespace PPDS.Migration.Import
{
    /// <summary>A plan that cannot be executed safely. No target writes have been started.</summary>
    public sealed class ImportRefusedException : InvalidOperationException
    {
        /// <summary>Machine-readable refusal reason.</summary>
        public string Reason { get; }

        /// <summary>Creates an import refusal with an actionable explanation.</summary>
        public ImportRefusedException(string reason, string message) : base(message)
        {
            Reason = reason;
        }
    }

    /// <summary>
    /// Checks import intent without side effects. Only <see cref="EnsureNoElasticTablesAsync"/> needs a connection.
    /// </summary>
    public static class ImportPlanGuard
    {
        /// <summary>Only the three write modes can be applied to an entire import.</summary>
        public static void ValidateMode(ImportMode mode)
        {
            if (mode == ImportMode.Skip)
            {
                throw new ImportRefusedException("SkipIsPerTable",
                    "Import mode Skip applies to one table. Set importMode=\"skip\" on that table in the schema. " +
                    "Choose Create, Update or Upsert for the whole import.");
            }
            if (mode is not (ImportMode.Create or ImportMode.Update or ImportMode.Upsert))
            {
                throw new ImportRefusedException("ModeNotImplemented",
                    "Unsupported import mode. Choose Create, Update or Upsert.");
            }
        }

        /// <summary>
        /// Refuses any request to change shared plug-in registrations before processing the first table.
        /// An explicit table skip has no effects, regardless of its other settings.
        /// </summary>
        public static void ValidateSchema(MigrationSchema schema, ImportOptions options)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (options == null) throw new ArgumentNullException(nameof(options));
            ValidateMode(options.Mode);

            foreach (var table in schema.Entities)
            {
                if (table.ImportMode is { } mode && mode != ImportMode.Skip)
                    ValidateMode(mode);
            }

            if (!options.RespectDisablePluginsSetting)
                return;

            var affected = schema.Entities
                .Where(table => table.ImportMode != ImportMode.Skip && table.DisablePlugins)
                .Select(table => table.LogicalName)
                .ToArray();
            if (affected.Length != 0)
            {
                throw new ImportRefusedException("SharedPluginDisable",
                    $"Cannot import with disableplugins=true on these tables: {string.Join(", ", affected)}. " +
                    "Import cannot disable shared plug-in registrations. Set disableplugins=false and run with normal logic. " +
                    "If bypass is needed, authorize it separately for specific target steps on the request.");
            }
        }

        /// <summary>
        /// Refuses a schema with an elastic table, and one with a table whose type the environment does not give (#45). A row
        /// of an elastic table is identified by its partition too, which an archive does not hold. An import checks its
        /// target itself. Call this earlier to refuse before other work, such as an export.
        /// </summary>
        /// <param name="schema">The tables. One with import mode Skip is not read or written, so it is not checked.</param>
        /// <param name="pool">The environment to ask.</param>
        /// <param name="environment">What to call that environment in the message, such as "target" or "source".</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="ImportRefusedException">A table is elastic, or its type is not known.</exception>
        public static async Task EnsureNoElasticTablesAsync(
            MigrationSchema schema, IDataverseConnectionPool pool, string environment = "target", CancellationToken cancellationToken = default)
        {
            if (schema == null) throw new ArgumentNullException(nameof(schema));
            if (pool == null) throw new ArgumentNullException(nameof(pool));

            var tables = schema.Entities.Where(table => table.ImportMode != ImportMode.Skip)
                .Select(table => table.LogicalName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (tables.Length == 0)
                return;

            var filter = new MetadataFilterExpression(LogicalOperator.And);
            filter.Conditions.Add(new MetadataConditionExpression(
                nameof(EntityMetadata.LogicalName), MetadataConditionOperator.In, tables.Select(table => table.ToLowerInvariant()).ToArray()));
            var response = await pool.ExecuteAsync(new RetrieveMetadataChangesRequest
            {
                Query = new EntityQueryExpression
                {
                    Criteria = filter,
                    Properties = new MetadataPropertiesExpression(nameof(EntityMetadata.LogicalName), nameof(EntityMetadata.TableType))
                }
            }, cancellationToken).ConfigureAwait(false) as RetrieveMetadataChangesResponse;

            var types = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var table in response?.EntityMetadata ?? [])
                types[table.LogicalName] = table.TableType;

            const string wayOut = "To go on without it, set importMode=\"skip\" on the table in the schema, or remove it from the schema and export again.";
            var elastic = tables.Where(table => types.TryGetValue(table, out var type) && string.Equals(type, "Elastic", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (elastic.Length > 0)
                throw new ImportRefusedException("ElasticTable",
                    $"Import and copy do not support elastic tables. Elastic in the {environment} environment: {string.Join(", ", elastic)}. {wayOut}");

            var unknown = tables.Where(table => !types.TryGetValue(table, out var type) || string.IsNullOrEmpty(type)).ToArray();
            if (unknown.Length > 0)
                throw new ImportRefusedException("TableTypeUnknown",
                    $"The {environment} environment did not say whether these tables are elastic, which import and copy do not support: " +
                    $"{string.Join(", ", unknown)}. Check that each table exists there and that your user can read its definition. {wayOut}");
        }
    }
}
