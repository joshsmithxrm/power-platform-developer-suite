using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Metadata.Models;

namespace PPDS.Cli.Services.Data;

/// <summary>What <c>data update</c> would change in one record.</summary>
/// <param name="Id">The record's id.</param>
/// <param name="Name">The value of the table's primary name column, or null when it has none.</param>
/// <param name="Found">False when Dataverse has no such record; then nothing is known about its current values.</param>
/// <param name="Changes">Each column to write, with its current and its new value.</param>
public sealed record UpdatePreviewRecord(Guid Id, string? Name, bool Found, IReadOnlyList<UpdatePreviewChange> Changes);

/// <summary>One column of an <see cref="UpdatePreviewRecord"/>.</summary>
/// <param name="Field">The column's logical name.</param>
/// <param name="Current">The value now.</param>
/// <param name="New">The value that would be written.</param>
/// <param name="CurrentUnknown">
/// True when Dataverse returned no value and may have withheld one: the column cannot be read, or column-level security
/// protects it. The column may then hold a value.
/// </param>
public sealed record UpdatePreviewChange(string Field, UpdatePreviewValue Current, UpdatePreviewValue New, bool CurrentUnknown)
{
    /// <summary>Whether writing the new value leaves the column as it is.</summary>
    public bool IsUnchanged => !CurrentUnknown && string.Equals(Current.Value, New.Value, StringComparison.Ordinal);
}

/// <summary>A column's value as text that does not depend on the machine's culture.</summary>
/// <param name="Value">
/// The value: text as it is, a number, true or false, a date as in <c>--set</c>, a choice's number or a lookup's id.
/// Null when the column is empty.
/// </param>
/// <param name="Label">The choice's label or the name of the record a lookup points to, when known.</param>
/// <param name="IsText">Whether the column holds text.</param>
public sealed record UpdatePreviewValue(string? Value, string? Label = null, bool IsText = false)
{
    internal static UpdatePreviewValue From(object? value, AttributeMetadataDto? column) => value switch
    {
        null or "" => new(Value: null), // Dataverse stores empty text as no value
        string text => new(text, IsText: true),
        OptionSetValue choice => new(
            choice.Value.ToString(CultureInfo.InvariantCulture),
            column?.Options?.FirstOrDefault(o => o.Value == choice.Value)?.Label),
        EntityReference lookup => new(lookup.Id.ToString("D"), lookup.Name),
        Money money => new(Number(money.Value)),
        decimal number => new(Number(number)),
        double number => new(number.ToString("R", CultureInfo.InvariantCulture)),
        bool flag => new(flag ? "true" : "false"),
        DateTime date => new(date.ToString(
            IsDateOnly(column) ? "yyyy-MM-dd" : "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
        IFormattable other => new(other.ToString(null, CultureInfo.InvariantCulture)),
        _ => new(value.ToString())
    };

    // A stored 1.5 comes back as 1.5000000000, which is the same number.
    private static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static bool IsDateOnly(AttributeMetadataDto? column) =>
        column?.DateTimeBehavior == "DateOnly" ||
        (column?.DateTimeBehavior == "TimeZoneIndependent" && column.Format == "DateOnly");
}
