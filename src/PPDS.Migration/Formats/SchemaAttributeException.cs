using System;
using System.Collections.Generic;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// A schema file, or the schema inside a data archive, holds a per-table or per-field setting that PPDS cannot read
    /// exactly: a value that is not one of the accepted values (an empty value included), or an attribute whose name
    /// differs from a known attribute only by case (for example <c>importmode</c> for <c>importMode</c>).
    /// </summary>
    /// <remarks>
    /// <see cref="CmtSchemaReader"/> throws it while reading, so nothing is exported or imported with a mode PPDS
    /// did not read (#2081). It derives from <see cref="FormatException"/>. Attributes PPDS does not know at all are
    /// still ignored. Each surface reports it with <see cref="ErrorCode"/>.
    /// </remarks>
    public sealed class SchemaAttributeException : FormatException
    {
        /// <summary>The error code every surface reports (<c>ErrorCodes.Validation.SchemaAttributeInvalid</c> in the CLI).</summary>
        public const string Code = "Validation.SchemaAttributeInvalid";

        private SchemaAttributeException(
            string message,
            string entityName,
            string? fieldName,
            string attributeName,
            string expectedAttributeName,
            string? value,
            IReadOnlyList<string> acceptedValues)
            : base(message)
        {
            EntityName = entityName;
            FieldName = fieldName;
            AttributeName = attributeName;
            ExpectedAttributeName = expectedAttributeName;
            Value = value;
            AcceptedValues = acceptedValues;
        }

        /// <summary>The error code: <see cref="Code"/>.</summary>
        public string ErrorCode => Code;

        /// <summary>The logical name of the table whose element holds the attribute.</summary>
        public string EntityName { get; }

        /// <summary>The logical name of the field whose element holds the attribute; null for a table attribute.</summary>
        public string? FieldName { get; }

        /// <summary>The attribute's name as written in the file.</summary>
        public string AttributeName { get; }

        /// <summary>The spelling PPDS reads (for example <c>importMode</c>).</summary>
        public string ExpectedAttributeName { get; }

        /// <summary>The attribute's value as written in the file.</summary>
        public string? Value { get; }

        /// <summary>The values the attribute accepts (any case, surrounding white space ignored).</summary>
        public IReadOnlyList<string> AcceptedValues { get; }

        /// <summary>Builds the exception for a value that is not one of <paramref name="acceptedValues"/>.</summary>
        internal static SchemaAttributeException UnreadableValue(
            string entityName, string? fieldName, string attributeName, string value, IReadOnlyList<string> acceptedValues)
        {
            var shown = string.IsNullOrWhiteSpace(value) ? "an empty value" : $"the value \"{value}\"";
            var message =
                $"The migration schema cannot be read: {Describe(entityName, fieldName)} has {attributeName} with {shown}, " +
                $"which is not one of the accepted values: {string.Join(", ", acceptedValues)} (any case, surrounding spaces ignored). " +
                $"Correct the attribute in the schema file, or remove it, then run the command again. Nothing is exported or imported until then.";
            return new SchemaAttributeException(message, entityName, fieldName, attributeName, attributeName, value, acceptedValues);
        }

        /// <summary>Builds the exception for an attribute named <paramref name="writtenName"/> where PPDS reads only <paramref name="expectedName"/>.</summary>
        internal static SchemaAttributeException MisspelledName(
            string entityName, string? fieldName, string writtenName, string expectedName, string value, IReadOnlyList<string> acceptedValues)
        {
            var message =
                $"The migration schema cannot be read: {Describe(entityName, fieldName)} has an attribute named '{writtenName}', " +
                $"which PPDS reads only when spelled '{expectedName}' (attribute names are case-sensitive). " +
                $"Rename it to '{expectedName}' (accepted values: {string.Join(", ", acceptedValues)}), then run the command again. Nothing is exported or imported until then.";
            return new SchemaAttributeException(message, entityName, fieldName, writtenName, expectedName, value, acceptedValues);
        }

        private static string Describe(string entityName, string? fieldName) =>
            fieldName is null ? $"table '{entityName}'" : $"field '{fieldName}' of table '{entityName}'";
    }
}
