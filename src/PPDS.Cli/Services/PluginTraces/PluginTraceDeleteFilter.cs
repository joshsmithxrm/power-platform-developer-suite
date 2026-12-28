using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.InputRules;

namespace PPDS.Cli.Services.PluginTraces;

/// <summary>
/// The check every filter delete of plug-in traces passes before anything is read: the filter must
/// add at least one condition that can restrict which traces match. A filter that restricts nothing
/// would delete every trace; deleting every trace is the separate, explicit
/// <see cref="IPluginTraceService.DeleteAllAsync"/>.
/// </summary>
public static class PluginTraceDeleteFilter
{
    /// <summary>Checks and parses the targeted trace ids before connecting.</summary>
    public static Guid[] ParseIds(string[] ids)
    {
        var parsed = new Guid[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            if (!RecordIdText.TryParse(ids[i], out parsed[i]))
            {
                throw new PpdsValidationException("ids", $"Entry {i + 1} of 'ids' is invalid: {RecordIdText.Rule}.")
                {
                    Context = new Dictionary<string, object> { ["field"] = "ids" }
                };
            }
        }

        return parsed;
    }

    /// <summary>The field named when the filter as a whole restricts nothing.</summary>
    public const string FilterField = "filter";

    /// <summary>
    /// Refuses a filter delete whose filter adds no effective condition, or whose dates are not UTC.
    /// </summary>
    /// <param name="filter">The filter of the delete.</param>
    /// <param name="utcNow">The current time in UTC; an end date at or near it restricts nothing.</param>
    /// <param name="namePrefix">What the caller's input puts before <c>typeName</c>, <c>messageName</c> and <c>primaryEntity</c>.</param>
    /// <exception cref="PpdsValidationException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> naming <see cref="FilterField"/> when the filter
    /// restricts nothing, or naming the date field that is not UTC or the name without a letter from A to Z or a digit.
    /// </exception>
    public static void EnsureRestricts(PluginTraceFilter? filter, DateTime utcNow, string namePrefix = "")
    {
        if (filter?.CreatedAfter is { Kind: not DateTimeKind.Utc })
        {
            throw new PpdsValidationException(nameof(PluginTraceFilter.CreatedAfter),
                "The start date of a plug-in trace delete must be a UTC time.");
        }

        if (filter?.CreatedBefore is { Kind: not DateTimeKind.Utc })
        {
            throw new PpdsValidationException(nameof(PluginTraceFilter.CreatedBefore),
                "The end date of a plug-in trace delete must be a UTC time.");
        }

        // Before the filter as a whole, so that the refusal is about the name.
        EnsureComparable(namePrefix + "typeName", filter?.TypeName,
            "Give the whole type text that the trace list shows.");
        EnsureComparable(namePrefix + "typeNameContains", filter?.TypeNameContains,
            "Give the whole type text that the trace list shows.");
        EnsureComparable(namePrefix + "messageName", filter?.MessageName, "Delete these traces by their IDs.");
        EnsureComparable(namePrefix + "primaryEntity", filter?.PrimaryEntity, "Delete these traces by their IDs.");

        if (filter == null || !HasEffectiveCondition(filter, utcNow))
        {
            throw new PpdsValidationException(FilterField,
                "The filter does not restrict which plug-in traces are deleted, so it would delete every trace. " +
                "Give at least one filter value that is not empty. Deleting every trace is a separate, explicit operation.");
        }
    }

    private static void EnsureComparable(string field, string? value, string instead)
    {
        if (!string.IsNullOrWhiteSpace(value) && !TextRestricts(value))
        {
            throw new PpdsValidationException(field,
                $"'{field}' needs at least one letter from A to Z or a digit. Dataverse ignores some other characters, " +
                "and PPDS cannot tell whether it ignores these, so the delete could take traces without a name. " +
                $"Nothing was deleted. {instead}");
        }
    }

    /// <summary>What a refusal says happened when the filter was a delete's.</summary>
    public const string NothingDeleted = "nothing was deleted";

    /// <summary>What a refusal says happened when the filter was a list's.</summary>
    public const string NothingListed = "nothing was listed";

    /// <summary>How the one accepted form of a filter date is described in errors.</summary>
    public const string InstantFormDescription =
        "a date and time written yyyy-MM-ddTHH:mm:ss, optionally with a fraction of a second, followed directly by Z " +
        "or an offset written +HH:mm or -HH:mm, for example 2026-11-25T09:30:00Z or 2026-11-25T09:30:00+05:30";

    // \A and \z: `$` would also match before a trailing newline. [0-9], not \d, which matches any
    // Unicode digit. Nothing around the value is trimmed.
    private static readonly Regex InstantForm = new(
        @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant);

    private static readonly string[] InstantFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
    ];

    /// <summary>
    /// Reads a filter date written in the one accepted form (<see cref="InstantFormDescription"/>), in
    /// the invariant culture and the Gregorian calendar whatever the process's culture, as that exact
    /// instant in UTC.
    /// </summary>
    /// <param name="text">The date as given; it is not trimmed.</param>
    /// <param name="field">The field named when the date is refused.</param>
    /// <param name="outcome">What the refusal says happened: <see cref="NothingDeleted"/> or <see cref="NothingListed"/>.</param>
    /// <returns>The instant, with <see cref="DateTimeKind.Utc"/>.</returns>
    /// <exception cref="PpdsValidationException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> naming <paramref name="field"/> for anything else.
    /// </exception>
    public static DateTime ParseInstant(string text, string field, string outcome = NothingDeleted)
    {
        if (InstantForm.IsMatch(text)
            && DateTimeOffset.TryParseExact(text, InstantFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var instant))
        {
            return instant.UtcDateTime;
        }

        throw new PpdsValidationException(field,
            $"The filter's {field} must be {InstantFormDescription}; {outcome}.");
    }

    /// <summary>
    /// Reads a filter mode: <c>Synchronous</c>, <c>Asynchronous</c>, or the short forms <c>Sync</c> and
    /// <c>Async</c> that <c>pluginTraces/list</c> writes, in any letter case. No number, nothing around it.
    /// </summary>
    /// <param name="text">The mode as given; it is not trimmed.</param>
    /// <param name="field">The field named when the mode is refused.</param>
    /// <param name="outcome">What the refusal says happened: <see cref="NothingDeleted"/> or <see cref="NothingListed"/>.</param>
    /// <returns>The mode.</returns>
    /// <exception cref="PpdsValidationException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> naming <paramref name="field"/> for anything else.
    /// </exception>
    public static PluginTraceMode ParseMode(string text, string field, string outcome = NothingDeleted)
        => ReadMode(text) ?? throw new PpdsValidationException(field,
            $"The filter's {field} must be Synchronous or Asynchronous (or Sync or Async); {outcome}.");

    /// <summary>The mode that <paramref name="text"/> names as <see cref="ParseMode"/> reads it, or null when it names none.</summary>
    /// <param name="text">The mode as given; it is not trimmed.</param>
    /// <returns>The mode, or null.</returns>
    public static PluginTraceMode? ReadMode(string text) => text.ToLowerInvariant() switch
    {
        "synchronous" or "sync" => PluginTraceMode.Synchronous,
        "asynchronous" or "async" => PluginTraceMode.Asynchronous,
        _ => null,
    };

    /// <summary>
    /// Reads a filter correlation id in the one spelling the record-id rule accepts (<see cref="RecordIdText.Rule"/>).
    /// </summary>
    /// <param name="text">The id as given; it is not trimmed.</param>
    /// <param name="field">The field named when the id is refused.</param>
    /// <returns>The id.</returns>
    /// <exception cref="PpdsValidationException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> naming <paramref name="field"/> for anything else.
    /// </exception>
    public static Guid ParseCorrelationId(string text, string field)
    {
        if (RecordIdText.TryParse(text, out var id))
        {
            return id;
        }

        throw new PpdsValidationException(field,
            $"The filter's {field} must be a GUID: {RecordIdText.Rule}; nothing was deleted.");
    }

    /// <summary>
    /// Whether a text filter value adds a condition: it has an ASCII letter or digit. When Dataverse compares
    /// text it ignores some characters, among them U+FEFF, U+FFFD and letters of some alphabets, such as
    /// Ethiopic and Khmer, so a value of only those equals an empty name. It compares others, such as Cyrillic,
    /// but no list says which, so a value needs a character that is known to count.
    /// </summary>
    /// <param name="value">The text value.</param>
    /// <returns><c>true</c> when the value can restrict which traces match.</returns>
    public static bool TextRestricts(string? value)
        => value is not null && value.Any(char.IsAsciiLetterOrDigit);

    private static bool HasEffectiveCondition(PluginTraceFilter filter, DateTime utcNow)
        => TextRestricts(filter.TypeName)
            || TextRestricts(filter.TypeNameContains)
            || TextRestricts(filter.MessageName)
            || TextRestricts(filter.PrimaryEntity)
            || filter.Mode.HasValue
            || filter.OperationType.HasValue
            || filter.MinDepth > 1                 // every trace has a depth of at least 1
            || filter.MaxDepth.HasValue
            || filter.CreatedAfter.HasValue
            // Every trace was created before now; an end date less than the shortest age ago
            // restricts (nearly) nothing, as for the age delete.
            || filter.CreatedBefore <= utcNow - PluginTraceAge.MinAge
            || filter.MinDurationMs > 0            // a duration is never negative
            || filter.MaxDurationMs.HasValue
            || filter.HasException.HasValue
            || filter.CorrelationId.HasValue
            || filter.RequestId.HasValue
            || filter.PluginStepId.HasValue;
}
