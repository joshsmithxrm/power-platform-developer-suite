using System;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// The UTC form of a date in an exported file, independent of the time zone of the machine that exports (#2116).
    /// </summary>
    internal static class ArchiveDateTime
    {
        /// <summary>
        /// A value with no zone, as Dataverse returns date-only and time-zone-independent columns, keeps its date and
        /// time. Any other value is the same instant in UTC.
        /// </summary>
        public static DateTime ToUtc(DateTime value) => value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
    }
}
