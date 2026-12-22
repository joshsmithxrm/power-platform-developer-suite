using System;
using System.Collections.Generic;
using System.Linq;
using PPDS.Migration.Formats;
using PPDS.Migration.Models;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// How far an import moves the dates of columns with a relative <see cref="DateMode"/>: once for the whole import,
    /// so that every table and every retry moves by the same amount.
    /// </summary>
    internal static class DateShiftPlan
    {
        /// <summary>Clocks of the exporting and the importing machine may differ. Beyond this, the time is wrong.</summary>
        private static readonly TimeSpan ClockTolerance = TimeSpan.FromDays(1);

        /// <summary>The time from the export to <paramref name="now"/>, or zero when no column asks for a shift.</summary>
        /// <exception cref="ImportRefusedException">The export time is not known, or a date cannot be moved that far.</exception>
        public static TimeSpan Resolve(MigrationData data, DateTime now)
        {
            var columns = data.Schema.Entities
                .Where(table => table.ImportMode != ImportMode.Skip)
                .SelectMany(table => table.Fields.Where(f => f.DateMode != DateMode.Absolute)
                    .Select(field => (Table: table.LogicalName, Field: field.LogicalName, Mode: field.DateMode)))
                .ToList();
            if (columns.Count == 0)
                return TimeSpan.Zero;

            var exportedAt = data.ExportedAt == default ? default : ArchiveDateTime.ToUtc(data.ExportedAt);
            if (exportedAt == default || exportedAt - now > ClockTolerance)
            {
                throw new ImportRefusedException("ExportTimeUnknown",
                    $"The schema moves the dates of {string.Join(", ", columns.Select(c => $"{c.Table}.{c.Field}"))} by the time " +
                    "since the export (dateMode), but the archive has no usable export time: the timestamp of data.xml is missing, " +
                    "unreadable or in the future. Nothing was imported. Export the data again, or remove dateMode from these " +
                    "columns to import the dates unchanged.");
            }

            var elapsed = now > exportedAt ? now - exportedAt : TimeSpan.Zero;
            var outOfRange = new List<string>();
            foreach (var (table, field, mode) in columns)
            {
                if (data.EntityData.TryGetValue(table, out var records)
                    && records.Any(record => record.Attributes.TryGetValue(field, out var value) && value is DateTime date && !CanShift(date, mode, elapsed)))
                {
                    outOfRange.Add($"{table}.{field}");
                }
            }

            if (outOfRange.Count > 0)
            {
                throw new ImportRefusedException("DateOutOfRange",
                    $"A date in {string.Join(", ", outOfRange)} cannot be moved by the time since the export, because it would " +
                    "be later than the year 9999. Nothing was imported. Correct the date, or remove dateMode from the column.");
            }

            return elapsed;
        }

        private static bool CanShift(DateTime date, DateMode mode, TimeSpan elapsed)
        {
            try
            {
                DateShifter.Shift(date, mode, elapsed);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
    }
}
