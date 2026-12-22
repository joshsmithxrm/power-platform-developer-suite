using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;

namespace PPDS.Migration.Formats
{
    /// <summary>
    /// The one format in which each column type's values are written in a data archive's <c>data.xml</c>, read
    /// independently of the machine's culture (#1943).
    /// </summary>
    /// <remarks>
    /// The formats are those <see cref="CmtDataWriter"/> writes and Microsoft's Configuration Migration Tool writes:
    /// numbers in the invariant culture without group separators, yes/no values as <c>True</c>/<c>False</c>, and
    /// dates and times in UTC as <c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>. Each parser throws <see cref="FormatException"/>
    /// for any other form, and for a number outside its type's range.
    /// </remarks>
    internal static class CmtValueFormat
    {
        // [0-9], not \d: \d also matches digits of other scripts. \z, not $: $ also accepts a trailing line break.
        private static readonly Regex IntegerPattern =
            new(@"^[+-]?[0-9]+\z", RegexOptions.CultureInvariant);

        private static readonly Regex DecimalPattern =
            new(@"^[+-]?[0-9]+(\.[0-9]+)?\z", RegexOptions.CultureInvariant);

        private static readonly Regex FloatPattern =
            new(@"^[+-]?[0-9]+(\.[0-9]+)?([eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);

        private static readonly Regex DateTimePattern =
            new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant);

        private static readonly Regex GuidPattern =
            new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\z", RegexOptions.CultureInvariant);

        private static readonly Regex ChoicesPattern =
            new(@"^\[-1,([+-]?[0-9]+,)*-1\]\z", RegexOptions.CultureInvariant);

        private static readonly string[] DateTimeFormats =
        {
            "yyyy-MM-dd'T'HH:mm:ssK",
            "yyyy-MM-dd'T'HH:mm:ss.fK",
            "yyyy-MM-dd'T'HH:mm:ss.ffK",
            "yyyy-MM-dd'T'HH:mm:ss.fffK",
            "yyyy-MM-dd'T'HH:mm:ss.ffffK",
            "yyyy-MM-dd'T'HH:mm:ss.fffffK",
            "yyyy-MM-dd'T'HH:mm:ss.ffffffK",
            "yyyy-MM-dd'T'HH:mm:ss.fffffffK",
        };

        /// <summary>
        /// Reads a whole number, choice, state or status value: an optional sign and digits. A leading U+2212 MINUS
        /// SIGN is read as '-': PPDS wrote whole numbers in the machine's culture before #1943, and cultures such as
        /// Swedish, Norwegian and Finnish write that sign, so archives exported there stay readable.
        /// </summary>
        public static int ParseInt32(string value)
        {
            value = NormalizeMinusSign(value);
            if (IntegerPattern.IsMatch(value)
                && int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result))
            {
                return result;
            }

            throw new FormatException();
        }

        /// <summary>Reads a big whole number: an optional sign and digits (a leading U+2212 is read as '-', as for <see cref="ParseInt32"/>).</summary>
        public static long ParseInt64(string value)
        {
            value = NormalizeMinusSign(value);
            if (IntegerPattern.IsMatch(value)
                && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result))
            {
                return result;
            }

            throw new FormatException();
        }

        private static string NormalizeMinusSign(string value) =>
            value.Length > 1 && value[0] == '−' ? "-" + value.Substring(1) : value;

        /// <summary>Reads a decimal or money value: an optional sign, digits, and at most one '.' followed by digits.</summary>
        public static decimal ParseDecimal(string value)
        {
            if (DecimalPattern.IsMatch(value)
                && decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var result))
            {
                // TryParse can round to fit the decimal coefficient or scale. Only redundant trailing
                // zeros may disappear, even when the value is near decimal.MaxValue.
                var point = value.IndexOf('.');
                if (point >= 0 && value.Length - point - 1 > result.Scale
                    && value.AsSpan(point + 1 + result.Scale).ContainsAnyExcept('0'))
                {
                    throw new FormatException();
                }

                return result;
            }

            throw new FormatException();
        }

        /// <summary>Reads a floating-point value: as a decimal value, with an optional exponent (for example 1E-05).</summary>
        public static double ParseDouble(string value)
        {
            if (FloatPattern.IsMatch(value)
                && double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var result)
                && !double.IsInfinity(result)
                && !double.IsNaN(result)
                && !(result == 0 && HasNonZeroMantissa(value)))
            {
                return result;
            }

            throw new FormatException();
        }

        // A literal such as 1e-400 underflows to 0; it is refused rather than read as a different value.
        private static bool HasNonZeroMantissa(string value)
        {
            foreach (var c in value)
            {
                if (c == 'e' || c == 'E')
                {
                    break;
                }

                if (c >= '1' && c <= '9')
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Reads a yes/no value: True or False in any letter case, or 1 or 0.</summary>
        public static bool ParseBoolean(string value)
        {
            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            throw new FormatException();
        }

        /// <summary>
        /// Reads a date and time: <c>yyyy-MM-ddTHH:mm:ss</c>, up to seven fraction digits, and a zone (<c>Z</c> or
        /// <c>+hh:mm</c>/<c>-hh:mm</c>). The result is the same instant in UTC, with <see cref="DateTimeKind.Utc"/>.
        /// </summary>
        public static DateTime ParseDateTime(string value)
        {
            if (DateTimePattern.IsMatch(value)
                && DateTimeOffset.TryParseExact(value, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
            {
                return result.UtcDateTime;
            }

            throw new FormatException();
        }

        /// <summary>Reads an id: 32 hexadecimal digits in groups 8-4-4-4-12, optionally in one pair of braces.</summary>
        public static Guid ParseGuid(string value)
        {
            var inner = value.Length == 38 && value[0] == '{' && value[37] == '}'
                ? value.Substring(1, 36)
                : value;

            if (GuidPattern.IsMatch(inner))
            {
                return Guid.ParseExact(inner, "D");
            }

            throw new FormatException();
        }

        /// <summary>
        /// Writes the values of a choices (multi-select) column: in brackets,
        /// with a -1 before the first and after the last, for example <c>[-1,100000000,100000001,-1]</c>. This is how others
        /// describe the files of the Configuration Migration Tool. Microsoft's documentation does not cover it. No choice at
        /// all is <c>[-1,-1]</c>, which clears the column on import. A column that is left out is not changed.
        /// </summary>
        public static string FormatChoices(OptionSetValueCollection choices)
        {
            var text = new System.Text.StringBuilder("[-1,");
            foreach (var choice in choices)
                text.Append(choice.Value.ToString(CultureInfo.InvariantCulture)).Append(',');
            return text.Append("-1]").ToString();
        }

        /// <summary>Reads what <see cref="FormatChoices"/> writes.</summary>
        public static OptionSetValueCollection ParseChoices(string value)
        {
            if (!ChoicesPattern.IsMatch(value))
                throw new FormatException();

            var parts = value.Substring(1, value.Length - 2).Split(',');
            var choices = new OptionSetValueCollection();
            for (var i = 1; i < parts.Length - 1; i++)
                choices.Add(new OptionSetValue(ParseInt32(parts[i])));
            return choices;
        }

        /// <summary>
        /// True for a column type whose values have one format in the archive. Text has none, and neither do files,
        /// party lists and types PPDS does not know.
        /// </summary>
        public static bool HasFixedFormat(string? type) => type?.ToLowerInvariant() is
            "int" or "integer" or "number" or "bigint" or "decimal" or "money" or "float" or "double" or
            "bool" or "boolean" or "datetime" or "guid" or "uniqueidentifier" or
            "optionset" or "optionsetvalue" or "picklist" or "state" or "status" or
            "optionsetvaluecollection" or "virtual" or
            "lookup" or "customer" or "owner" or "entityreference";

        /// <summary>The end of the refusal sentence for a column type: what the value should have been.</summary>
        public static string Describe(string type) => type switch
        {
            "int" or "integer" or "number" or "bigint" =>
                "a whole number in the archive format: an optional sign and digits, for example -42, with no spaces or separators, within the column type's range.",
            "optionset" or "optionsetvalue" or "picklist" or "state" or "status" =>
                "a choice value in the archive format: a whole number, an optional sign and digits, for example 100000000.",
            "optionsetvaluecollection" =>
                "a list of choices in the archive format: whole numbers in brackets, with -1 before the first and after the last, for example [-1,100000000,100000001,-1].",
            // PPDS 1.x gave choices and image columns this type, and wrote the name of a .NET class as the value.
            "virtual" =>
                "a list of choices in the archive format, for example [-1,100000000,100000001,-1]. PPDS 1.x did not export the values of choices and image columns. If it wrote this archive, generate the schema and export the data again, or delete the values of this column.",
            "partylist" =>
                "something an import can write: activity parties, such as the recipients of an email, are not supported. Generate the schema and export the data again, which leaves the column out, or delete the values of this column.",
            "managedproperty" or "calendarrules" =>
                "something an import can write: PPDS 1.x did not export the values of this kind of column. Generate the schema and export the data again, which leaves the column out, or delete the values of this column.",
            "decimal" or "money" =>
                "a decimal number in the archive format: an optional sign, digits, and at most one '.' as the decimal point followed by digits, for example -1234.5, with no spaces, group separators or exponent. The value must fit a decimal without rounding.",
            "float" or "double" =>
                "a floating-point number in the archive format: an optional sign, digits, at most one '.' as the decimal point followed by digits, and optionally an exponent, for example -1234.5 or 1E-05, with no spaces or group separators, within the type's range.",
            "bool" or "boolean" =>
                "a yes/no value in the archive format: True or False (any letter case), or 1 or 0.",
            "datetime" =>
                "a date and time in the archive format: yyyy-MM-ddTHH:mm:ss with up to seven fraction digits and a zone, Z or +hh:mm, for example 2026-01-15T09:30:00.0000000Z.",
            "guid" or "uniqueidentifier" =>
                "an id in the archive format: 32 hexadecimal digits in groups 8-4-4-4-12, optionally in braces.",
            "lookup" or "customer" or "owner" or "entityreference" =>
                "a lookup in the archive format: an id of 32 hexadecimal digits in groups 8-4-4-4-12 (optionally in braces), with the table named in lookupentity.",
            _ => "in the archive format of its type.",
        };
    }
}
