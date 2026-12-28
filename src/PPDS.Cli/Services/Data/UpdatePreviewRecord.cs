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

/// <summary>One value of a record that <c>data create</c> would create.</summary>
/// <param name="Field">The column's logical name.</param>
/// <param name="Value">The value that would be written.</param>
public sealed record NewRecordValue(string Field, UpdatePreviewValue Value);

/// <summary>One column of an <see cref="UpdatePreviewRecord"/>.</summary>
/// <param name="Field">The column's logical name.</param>
/// <param name="Current">The value now.</param>
/// <param name="New">The value that would be written.</param>
/// <param name="CurrentUnknown">
/// True when the current value is not known here: Dataverse returned none and may have withheld one, because the column
/// cannot be read or column-level security protects it, or <see cref="UpdatePreviewValue.IsNotShown"/> is set.
/// </param>
public sealed record UpdatePreviewChange(string Field, UpdatePreviewValue Current, UpdatePreviewValue New, bool CurrentUnknown)
{
    /// <summary>Whether writing the new value leaves the column as it is.</summary>
    public bool IsUnchanged => !CurrentUnknown && Current.Value == New.Value && Current.Table == New.Table;
}

/// <summary>A column's value as text that does not depend on the machine's culture.</summary>
/// <param name="Value">
/// The value: text as it is, a number, true or false, a date as in <c>--set</c>, the number of a choice or of each choice
/// with commas between, or a lookup's id. Null when the column is empty or <paramref name="IsNotShown"/> is set.
/// </param>
/// <param name="Label">The label of each choice or the name of the record a lookup points to, when known.</param>
/// <param name="IsText">Whether the column holds text.</param>
/// <param name="IsNotShown">Whether the column holds a value that has no short text, such as an image or a list of parties.</param>
/// <param name="Table">The table of the record a lookup points to, when the lookup can point to several tables.</param>
public sealed record UpdatePreviewValue(
    string? Value, string? Label = null, bool IsText = false, bool IsNotShown = false, string? Table = null)
{
    internal static UpdatePreviewValue From(object? value, AttributeMetadataDto? column) => value switch
    {
        null or "" => new(Value: null), // Dataverse stores empty text as no value
        string text => new(text, IsText: true),
        OptionSetValue choice => new(ChoiceNumber(choice), ChoiceLabel(choice, column)),
        OptionSetValueCollection { Count: 0 } or EntityCollection { Entities.Count: 0 } => new(Value: null),
        OptionSetValueCollection choices => new(
            string.Join(",", choices.Select(ChoiceNumber)),
            string.Join(", ", choices.Select(choice => ChoiceLabel(choice, column) ?? ChoiceNumber(choice)))),
        EntityReference lookup => new(
            lookup.Id.ToString("D"), lookup.Name, Table: column?.Targets is { Count: > 1 } ? lookup.LogicalName : null),
        Money money => new(Number(money.Value)),
        decimal number => new(Number(number)),
        double number => new(number.ToString("R", CultureInfo.InvariantCulture)),
        bool flag => new(flag ? "true" : "false"),
        DateTime date => new(date.ToString(
            IsDateOnly(column) ? "yyyy-MM-dd" : "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
        IFormattable other => new(other.ToString(null, CultureInfo.InvariantCulture)),
        _ => new(Value: null, IsNotShown: true)
    };

    private static string ChoiceNumber(OptionSetValue choice) => choice.Value.ToString(CultureInfo.InvariantCulture);

    private static string? ChoiceLabel(OptionSetValue choice, AttributeMetadataDto? column) =>
        column?.Options?.FirstOrDefault(o => o.Value == choice.Value)?.Label;

    // A stored 1.5 comes back as 1.5000000000, which is the same number.
    internal static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static bool IsDateOnly(AttributeMetadataDto? column) =>
        column?.DateTimeBehavior == "DateOnly" ||
        (column?.DateTimeBehavior == "TimeZoneIndependent" && column.Format == "DateOnly");
}
