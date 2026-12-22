using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.Infrastructure.InputRules;
using PPDS.Cli.Services.Data;
using PPDS.Dataverse.Metadata;

namespace PPDS.Cli.CsvLoader;

/// <summary>
/// Converts CSV cells to Dataverse values by the target column's type, through <see cref="ColumnValueConverter"/>:
/// numbers in the invariant culture in one exact form, never guessed and never in the machine's culture (#1916).
/// </summary>
public sealed class CsvRecordParser
{
    /// <summary>
    /// Converts a CSV cell for the column.
    /// </summary>
    /// <param name="csvValue">The raw string value from the CSV.</param>
    /// <param name="attributeMetadata">The target attribute metadata.</param>
    /// <param name="mapping">Optional column mapping with additional configuration.</param>
    /// <returns>The converted value, or null if the cell is empty or is not exact for the column.</returns>
    public object? CoerceValue(
        string? csvValue,
        AttributeMetadata attributeMetadata,
        ColumnMappingEntry? mapping = null)
    {
        var (success, value, _) = TryCoerceValue(csvValue, attributeMetadata, mapping);
        return success ? value : null;
    }

    /// <summary>
    /// Converts a CSV cell for the column, returning success status and, when it is refused, why. An empty cell is a
    /// success with no value. The reason repeats nothing of the cell.
    /// </summary>
    public (bool Success, object? Value, string? ErrorMessage) TryCoerceValue(
        string? csvValue,
        AttributeMetadata attributeMetadata,
        ColumnMappingEntry? mapping = null)
        => TryCoerceValue(csvValue, attributeMetadata, mapping, null, null);

    /// <summary>As above, with the decimal places of the environment's currencies and the currency the row gives the record.</summary>
    internal (bool Success, object? Value, string? ErrorMessage) TryCoerceValue(
        string? csvValue,
        AttributeMetadata attributeMetadata,
        ColumnMappingEntry? mapping,
        CurrencyPlaces? currencyPlaces,
        Guid? recordCurrency)
    {
        if (string.IsNullOrEmpty(csvValue))
        {
            return (true, null, null);
        }

        var result = ColumnValueConverter.Convert(csvValue, attributeMetadata,
            ValueOptions(mapping) with { CurrencyPlaces = currencyPlaces, RecordCurrency = recordCurrency });

        return (result.IsAdmitted, result.Value, result.Refusal);
    }

    /// <summary>The parts of a mapping entry that decide how a cell is read, for <c>data load</c> and <c>data update</c>.</summary>
    internal static ColumnValueOptions ValueOptions(ColumnMappingEntry? mapping) => new()
    {
        DateFormat = string.IsNullOrEmpty(mapping?.DateFormat) ? null : mapping.DateFormat,
        OptionLabels = mapping?.OptionsetMap
    };

    /// <summary>
    /// Why the mapping entry's <c>dateFormat</c> or <c>optionsetMap</c> cannot be used for the column, or null. Refused
    /// before any row is read, never ignored: the rows would then hold other values than the mapping says.
    /// </summary>
    internal static string? SettingsRefusal(ColumnMappingEntry? mapping, AttributeMetadata column)
    {
        if (!string.IsNullOrEmpty(mapping?.DateFormat))
        {
            if (column is not DateTimeAttributeMetadata)
            {
                return $"The mapping gives a dateFormat, but '{column.LogicalName}' is not a date and time column.";
            }

            if (ColumnValueConverter.DateFormatRefusal(mapping.DateFormat) is { } badFormat)
            {
                return badFormat;
            }
        }

        return mapping?.OptionsetMap is { Count: > 0 }
            && column.AttributeType is not (AttributeTypeCode.Picklist or AttributeTypeCode.State or AttributeTypeCode.Status)
                ? $"The mapping gives an optionsetMap, but '{column.LogicalName}' is not a choice column."
                : null;
    }

    /// <summary>
    /// Checks if a value is a GUID by the exact rule of <see cref="ColumnValueConverter"/>.
    /// </summary>
    public static bool IsGuid(string? value)
    {
        return RecordIdText.TryParse(value, out _);
    }
}
