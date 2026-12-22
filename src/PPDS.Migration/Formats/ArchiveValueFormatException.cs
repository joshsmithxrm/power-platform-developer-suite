using System;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// A value in a data archive's <c>data.xml</c> is not written in the fixed format of its column's type, so the
    /// archive is refused before any record from it is written.
    /// </summary>
    /// <remarks>
    /// Each column type is read in one format, independent of the machine's culture (#1943): whole numbers, choices,
    /// states and statuses as an optional sign and digits; decimal and money values as an optional sign, digits and
    /// at most one <c>.</c> followed by digits; floating-point values in the same form with an optional exponent;
    /// yes/no values as <c>True</c>, <c>False</c>, <c>1</c> or <c>0</c>; dates and times as ISO 8601 with seconds,
    /// up to seven fraction digits and a zone (<c>Z</c> or an offset); ids (id columns, lookups, record ids and
    /// many-to-many ids) as 8-4-4-4-12 hexadecimal digits, and a lookup with its <c>lookupentity</c>.
    /// The message names the table, the column and the record's position in the table, and never an id. Each surface
    /// reports it with <see cref="ErrorCode"/>.
    /// </remarks>
    public sealed class ArchiveValueFormatException : Exception
    {
        /// <summary>The error code every surface reports (<c>ErrorCodes.Validation.ArchiveValueInvalid</c> in the CLI).</summary>
        public const string Code = "Validation.ArchiveValueInvalid";

        internal ArchiveValueFormatException(string message, string entityName, string fieldName, string columnType, int recordPosition)
            : base(message)
        {
            EntityName = entityName;
            FieldName = fieldName;
            ColumnType = columnType;
            RecordPosition = recordPosition;
        }

        /// <summary>The error code: <see cref="Code"/>.</summary>
        public string ErrorCode => Code;

        /// <summary>The logical name of the table whose record holds the value.</summary>
        public string EntityName { get; }

        /// <summary>
        /// The logical name of the column that holds the value; <c>id</c> for a record's own id; the relationship's
        /// name for a many-to-many <c>sourceid</c> or <c>targetid</c>.
        /// </summary>
        public string FieldName { get; }

        /// <summary>The column's type as the archive gives it (for example <c>decimal</c>); <c>id</c> for a record's id or a many-to-many id.</summary>
        public string ColumnType { get; }

        /// <summary>
        /// The record's position among the table's records in <c>data.xml</c>, counting from 1; for a many-to-many
        /// id, the position of its <c>m2mrelationship</c> entry among the table's entries.
        /// </summary>
        public int RecordPosition { get; }
    }
}
