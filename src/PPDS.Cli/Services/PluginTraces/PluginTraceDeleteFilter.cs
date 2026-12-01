using System;
using System.Linq;
using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Services.PluginTraces;

/// <summary>
/// The check every filter delete of plug-in traces passes before anything is read: the filter must
/// add at least one condition that can restrict which traces match. A filter that restricts nothing
/// would delete every trace; deleting every trace is the separate, explicit
/// <see cref="IPluginTraceService.DeleteAllAsync"/>.
/// </summary>
public static class PluginTraceDeleteFilter
{
    /// <summary>The field named when the filter as a whole restricts nothing.</summary>
    public const string FilterField = "filter";

    /// <summary>
    /// Refuses a filter delete whose filter adds no effective condition, or whose dates are not UTC.
    /// </summary>
    /// <param name="filter">The filter of the delete.</param>
    /// <param name="utcNow">The current time in UTC; an end date at or near it restricts nothing.</param>
    /// <exception cref="PpdsValidationException">
    /// <see cref="ErrorCodes.Validation.InvalidValue"/> naming <see cref="FilterField"/> when the filter
    /// restricts nothing, or naming the date field that is not UTC.
    /// </exception>
    public static void EnsureRestricts(PluginTraceFilter? filter, DateTime utcNow)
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

        if (filter == null || !HasEffectiveCondition(filter, utcNow))
        {
            throw new PpdsValidationException(FilterField,
                "The filter does not restrict which plug-in traces are deleted, so it would delete every trace. " +
                "Give at least one filter value that is not empty. Deleting every trace is a separate, explicit operation.");
        }
    }

    /// <summary>
    /// Whether a text filter value adds a condition. Empty and whitespace values are absent, and a
    /// value made only of LIKE wildcards (<c>%</c>, <c>_</c>) and whitespace matches every name.
    /// </summary>
    /// <param name="value">The text value.</param>
    /// <returns><c>true</c> when the value can restrict which traces match.</returns>
    public static bool TextRestricts(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Any(c => c != '%' && c != '_' && !char.IsWhiteSpace(c));

    private static bool HasEffectiveCondition(PluginTraceFilter filter, DateTime utcNow)
        => TextRestricts(filter.TypeName)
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
