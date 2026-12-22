using System.Globalization;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Dataverse.Metadata.Authoring;

namespace PPDS.Cli.Services.Metadata.Authoring;

// Minimum and maximum of numeric columns (#1948). A bound the column type cannot hold is refused: a cast would clamp
// or round it and report success.
public partial class DataverseMetadataAuthoringService
{
    /// <summary>The range Dataverse supports for a column type, or null when the type takes no minimum or maximum.</summary>
    private static (double Min, double Max)? SupportedBounds(SchemaColumnType? columnType) => columnType switch
    {
        SchemaColumnType.Integer => (IntegerAttributeMetadata.MinSupportedValue, IntegerAttributeMetadata.MaxSupportedValue),
        SchemaColumnType.Decimal => (DecimalAttributeMetadata.MinSupportedValue, DecimalAttributeMetadata.MaxSupportedValue),
        SchemaColumnType.Double => (DoubleAttributeMetadata.MinSupportedValue, DoubleAttributeMetadata.MaxSupportedValue),
        SchemaColumnType.Money => (MoneyAttributeMetadata.MinSupportedValue, MoneyAttributeMetadata.MaxSupportedValue),
        _ => null
    };

    /// <summary>The numeric type of a column that was read, or null when it is not one that takes bounds.</summary>
    private static SchemaColumnType? NumericColumnType(AttributeMetadata column) => column switch
    {
        IntegerAttributeMetadata => SchemaColumnType.Integer,
        DecimalAttributeMetadata => SchemaColumnType.Decimal,
        DoubleAttributeMetadata => SchemaColumnType.Double,
        MoneyAttributeMetadata => SchemaColumnType.Money,
        _ => null
    };

    /// <summary>Refuses bounds that no column type accepts. Needs no knowledge of the column.</summary>
    private static void ValidateGivenBounds(double? min, double? max)
    {
        foreach (var (field, value) in new[] { ("MinValue", min), ("MaxValue", max) })
        {
            if (value is { } given && !double.IsFinite(given))
                throw InvalidBound(field, $"{field} must be a finite number.");
        }

        if (min > max)
            throw InvalidBound("MinValue", $"MinValue ({BoundText(min.Value)}) cannot be greater than MaxValue ({BoundText(max.Value)}).");
    }

    /// <summary>Refuses bounds that the column's own type does not accept.</summary>
    private static void ValidateBoundsForType(double? min, double? max, SchemaColumnType? columnType, string typeName)
    {
        foreach (var (field, value) in new[] { ("MinValue", min), ("MaxValue", max) })
        {
            if (value is not { } given)
                continue;
            if (SupportedBounds(columnType) is not { } range)
                throw InvalidBound(field, $"{field} does not apply to a column of type {typeName}. Only Integer, Decimal, Double and Money columns take a minimum and maximum.");

            var whole = columnType == SchemaColumnType.Integer;
            if (given < range.Min || given > range.Max || (whole && given != Math.Truncate(given)))
                throw InvalidBound(field,
                    $"{field} ({BoundText(given)}) is not valid for a column of type {typeName}. Give a {(whole ? "whole " : "")}number from {BoundText(range.Min)} to {BoundText(range.Max)}.");

            // Dataverse keeps 15 digits of a Decimal bound, as the cast to decimal does, and rounds the rest.
            if (columnType == SchemaColumnType.Decimal && (double)(decimal)given != given)
                throw InvalidBound(field, $"{field} ({BoundText(given)}) cannot be kept exactly for a column of type {typeName}. Give at most 15 significant digits and 28 decimals.");
        }
    }

    private static string BoundText(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static MetadataValidationException InvalidBound(string field, string message)
        => new(MetadataErrorCodes.InvalidConstraint, $"{message} Nothing was changed.", field);
}
