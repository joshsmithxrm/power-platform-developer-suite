using System;
using System.Linq;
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

    /// <summary>Checks import intent without a connection or any side effects.</summary>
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
    }
}
