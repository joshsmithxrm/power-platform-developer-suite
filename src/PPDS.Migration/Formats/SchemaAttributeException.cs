using System;
using System.Collections.Generic;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// A schema file, or the schema inside a data archive, holds a per-table or per-field setting that PPDS cannot read
    /// exactly: a value that is not one of the accepted values (an empty value included, except for <c>etc</c>), or an
    /// attribute whose name differs from a known attribute only by case (for example <c>importmode</c> for
    /// <c>importMode</c>). A repeated table name also makes the settings ambiguous.
    /// </summary>
    /// <remarks>
    /// <see cref="CmtSchemaReader"/> throws it while reading, so nothing is exported or imported with a mode PPDS
    /// did not read (#2081). It derives from <see cref="FormatException"/>. Attributes PPDS does not know at all are
    /// still ignored. The message names the file that was read when the reader was given one. Each surface reports it
    /// with <see cref="ErrorCode"/>.
    /// </remarks>
    public sealed class SchemaAttributeException : FormatException
    {
        /// <summary>The error code every surface reports (<c>ErrorCodes.Validation.SchemaAttributeInvalid</c> in the CLI).</summary>
        public const string Code = "Validation.SchemaAttributeInvalid";

        private enum Problem { UnreadableValue, MisspelledName, DuplicateTable }

        private readonly Problem _problem;

        private SchemaAttributeException(
            Problem kind,
            string entityName,
            string? fieldName,
            string attributeName,
            string expectedAttributeName,
            string? value,
            IReadOnlyList<string> acceptedValues,
            string? schemaFile,
            string? archiveEntry,
            string? archiveFile,
            Exception? inner)
            : base(Compose(kind, entityName, fieldName, attributeName, expectedAttributeName, value, acceptedValues,
                schemaFile, archiveEntry, archiveFile), inner)
        {
            _problem = kind;
            EntityName = entityName;
            FieldName = fieldName;
            AttributeName = attributeName;
            ExpectedAttributeName = expectedAttributeName;
            Value = value;
            AcceptedValues = acceptedValues;
            SchemaFile = schemaFile;
            ArchiveEntry = archiveEntry;
            ArchiveFile = archiveFile;
        }

        /// <summary>The error code: <see cref="Code"/>.</summary>
        public string ErrorCode => Code;

        /// <summary>The logical name of the table whose element holds the attribute; empty for an attribute of the whole file.</summary>
        public string EntityName { get; }

        /// <summary>The logical name of the field whose element holds the attribute; null for a table attribute.</summary>
        public string? FieldName { get; }

        /// <summary>The attribute's name as written in the file.</summary>
        public string AttributeName { get; }

        /// <summary>The spelling PPDS reads (for example <c>importMode</c>).</summary>
        public string ExpectedAttributeName { get; }

        /// <summary>The attribute's value as written in the file.</summary>
        public string? Value { get; }

        /// <summary>The accepted values, or an empty list when the table name must be unique.</summary>
        public IReadOnlyList<string> AcceptedValues { get; }

        /// <summary>The path of the schema file that was read; null when the schema came from a stream or an archive.</summary>
        public string? SchemaFile { get; }

        /// <summary>The name of the schema entry inside a data archive (for example <c>data_schema.xml</c>); null for a schema file.</summary>
        public string? ArchiveEntry { get; }

        /// <summary>The path of the data archive that was read; null when it is not known or the schema is a file of its own.</summary>
        public string? ArchiveFile { get; }

        /// <summary>Builds the exception for a value that is not one of <paramref name="acceptedValues"/>.</summary>
        internal static SchemaAttributeException UnreadableValue(
            string entityName, string? fieldName, string attributeName, string value, IReadOnlyList<string> acceptedValues) =>
            new(Problem.UnreadableValue, entityName, fieldName, attributeName, attributeName, value, acceptedValues, null, null, null, null);

        /// <summary>Builds the exception for an attribute named <paramref name="writtenName"/> where PPDS reads only <paramref name="expectedName"/>.</summary>
        internal static SchemaAttributeException MisspelledName(
            string entityName, string? fieldName, string writtenName, string expectedName, string value, IReadOnlyList<string> acceptedValues) =>
            new(Problem.MisspelledName, entityName, fieldName, writtenName, expectedName, value, acceptedValues, null, null, null, null);

        internal static SchemaAttributeException DuplicateTable(string entityName) =>
            new(Problem.DuplicateTable, entityName, null, "name", "name", entityName, Array.Empty<string>(), null, null, null, null);

        /// <summary>The same refusal, naming the schema file that was read.</summary>
        /// <param name="schemaFile">The path of the schema file, as the caller gave it.</param>
        /// <returns>A new exception with the same details whose message names the file; this one is its inner exception.</returns>
        public SchemaAttributeException InSchemaFile(string schemaFile) =>
            new(_problem, EntityName, FieldName, AttributeName, ExpectedAttributeName, Value, AcceptedValues,
                schemaFile, null, null, this);

        /// <summary>The same refusal, naming the schema entry of a data archive and, when known, the archive.</summary>
        /// <param name="archiveEntry">The schema entry's name inside the archive (for example <c>data_schema.xml</c>).</param>
        /// <param name="archiveFile">The path of the archive, as the caller gave it; null when not known.</param>
        /// <returns>A new exception with the same details whose message names the entry and the archive; this one is its inner exception.</returns>
        public SchemaAttributeException InArchive(string archiveEntry, string? archiveFile) =>
            new(_problem, EntityName, FieldName, AttributeName, ExpectedAttributeName, Value, AcceptedValues,
                null, archiveEntry, archiveFile, this);

        private static string Compose(
            Problem kind,
            string entityName,
            string? fieldName,
            string attributeName,
            string expectedAttributeName,
            string? value,
            IReadOnlyList<string> acceptedValues,
            string? schemaFile,
            string? archiveEntry,
            string? archiveFile)
        {
            var subject = entityName.Length == 0 ? "the <entities> element"
                : fieldName is null ? $"table '{entityName}'" : $"field '{fieldName}' of table '{entityName}'";
            var accepted = expectedAttributeName == "etc"
                ? "a whole number (surrounding spaces ignored)"
                : $"one of {string.Join(", ", acceptedValues)} (any case, surrounding spaces ignored)";

            string where;
            var archiveAdvice = string.Empty;
            if (schemaFile is not null)
            {
                where = $"the schema file '{schemaFile}'";
            }
            else if (archiveEntry is not null)
            {
                where = archiveFile is null
                    ? $"{archiveEntry} inside the data archive"
                    : $"{archiveEntry} inside the data archive '{archiveFile}'";
                archiveAdvice = " For an archive written by 'ppds data export', you can instead correct the schema file it was exported with and export again.";
            }
            else
            {
                where = "the schema";
            }

            if (kind == Problem.DuplicateTable)
            {
                return $"The migration schema lists {subject} more than once in {where}. " +
                    $"Keep only one definition of this table and verify its import mode.{archiveAdvice}";
            }

            var problem = kind == Problem.MisspelledName
                ? $"{subject} has an attribute named '{attributeName}', which PPDS reads only when spelled '{expectedAttributeName}' (attribute names are case-sensitive). " +
                  $"Rename it to '{expectedAttributeName}' in {where}; its value must be {accepted}."
                : $"{subject} has {attributeName} with {(string.IsNullOrWhiteSpace(value) ? "an empty value" : $"the value \"{value}\"")}, " +
                  $"which is not {accepted}. " +
                  (expectedAttributeName == "importMode"
                      ? $"Correct importMode in {where}. Set importMode to 'skip' to exclude this table. " +
                        "Omitting importMode uses the import's default mode (Upsert unless overridden)."
                      : $"Correct or remove the attribute in {where}.");

            return $"The migration schema cannot be read: {problem}{archiveAdvice} Then run the command again; nothing is exported or imported until then.";
        }
    }
}
