using System;
using System.Collections.Generic;
using System.Linq;

namespace PPDS.Dataverse.Metadata.Authoring;

/// <summary>
/// The cascade actions of a one-to-many relationship and the values Microsoft documents as valid for each
/// ("Configure table relationship cascading behavior", the Valid options of each action). The CLI and MCP metadata
/// authoring surfaces read their help and their checks from this one table.
/// </summary>
public static class CascadeActionRules
{
    private static readonly CascadeBehavior[] AssignLike =
        [CascadeBehavior.Active, CascadeBehavior.Cascade, CascadeBehavior.NoCascade, CascadeBehavior.UserOwned];

    private static readonly Dictionary<string, CascadeBehavior[]> Valid = new(StringComparer.Ordinal)
    {
        ["Assign"] = AssignLike,
        ["Delete"] = [CascadeBehavior.Cascade, CascadeBehavior.RemoveLink, CascadeBehavior.Restrict],
        ["Merge"] = [CascadeBehavior.Cascade, CascadeBehavior.NoCascade],
        ["Reparent"] = AssignLike,
        ["Share"] = AssignLike,
        ["Unshare"] = AssignLike,
    };

    /// <summary>
    /// What Microsoft documents about changing Reparent or Share to NoCascade ("Create and edit relationships between
    /// tables", "Inherited access rights cleanup"; "How to clean up inherited access").
    /// </summary>
    public const string InheritedAccessCleanupNotice =
        "Reparent or Share changes to NoCascade, so Dataverse starts the inherited access rights cleanup system job: users who could open related records only through that cascading lose that access. The job can fail; check it under System Jobs.";

    /// <summary>Gets the six cascade actions an update can change, in their fixed order.</summary>
    public static IReadOnlyList<string> Actions { get; } = ["Assign", "Delete", "Merge", "Reparent", "Share", "Unshare"];

    /// <summary>Gets the values Microsoft documents as valid for <paramref name="action"/>.</summary>
    /// <param name="action">One of <see cref="Actions"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of <see cref="Actions"/>.</exception>
    public static IReadOnlyList<CascadeBehavior> ValidFor(string action)
        => Valid.TryGetValue(action, out var values)
            ? values
            : throw new ArgumentOutOfRangeException(nameof(action), action, "Not a cascade action.");

    // The tables whose rows can be merged ("Merge table rows using the Web API").
    private static readonly HashSet<string> MergeableTables = new(StringComparer.OrdinalIgnoreCase) { "account", "contact", "lead", "incident" };

    /// <summary>
    /// Gets the value a new relationship gets for <paramref name="action"/> when none is given: RemoveLink for Delete,
    /// Cascade for Merge when rows of the referenced table can be merged, and NoCascade otherwise.
    /// </summary>
    /// <param name="action">One of <see cref="Actions"/>.</param>
    /// <param name="referencedTable">The logical name of the referenced (parent) table.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of <see cref="Actions"/>.</exception>
    public static CascadeBehavior DefaultFor(string action, string referencedTable)
        => !ValidFor(action).Contains(CascadeBehavior.NoCascade) ? CascadeBehavior.RemoveLink
            : action == "Merge" && MergeableTables.Contains(referencedTable) ? CascadeBehavior.Cascade
            : CascadeBehavior.NoCascade;

    /// <summary>Gets whether <paramref name="value"/> is documented as valid for <paramref name="action"/>.</summary>
    /// <param name="action">One of <see cref="Actions"/>.</param>
    /// <param name="value">The cascade behaviour.</param>
    public static bool IsValid(string action, CascadeBehavior value) => ValidFor(action).Contains(value);

    /// <summary>
    /// Parses text given for <paramref name="action"/>: the exact name of a value valid for that action, in any letter
    /// case, with surrounding white space ignored. Nothing else is accepted: no number, no signed or zero-padded number,
    /// no list of names, no empty text, and no name of a value the action does not take. Every surface that takes a
    /// cascade value as text parses it here, so that the value used is always one the caller named.
    /// </summary>
    /// <param name="action">One of <see cref="Actions"/>.</param>
    /// <param name="text">The text given.</param>
    /// <param name="value">The value named, when the text names one valid for the action.</param>
    /// <returns>Whether <paramref name="text"/> names a value valid for <paramref name="action"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is not one of <see cref="Actions"/>.</exception>
    public static bool TryParse(string action, string? text, out CascadeBehavior value)
    {
        var valid = ValidFor(action);
        var trimmed = text?.Trim();
        foreach (var candidate in valid)
        {
            if (string.Equals(Enum.GetName(candidate), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Gets the message for text that <see cref="TryParse"/> refuses, such as "Invalid cascade delete behavior. Valid
    /// values: Cascade, RemoveLink or Restrict." It does not repeat the text given.
    /// </summary>
    /// <param name="action">One of <see cref="Actions"/>.</param>
    public static string InvalidValueMessage(string action)
    {
        var valid = Describe(action);
        return $"Invalid cascade {action.ToLowerInvariant()} behavior. Valid values: {valid}.";
    }

    /// <summary>Gets the valid values for <paramref name="action"/> as a list for help and messages, such as "Cascade, RemoveLink or Restrict".</summary>
    /// <param name="action">One of <see cref="Actions"/>.</param>
    public static string Describe(string action)
    {
        var names = ValidFor(action).Select(v => v.ToString()).ToArray();
        return names.Length == 1 ? names[0] : string.Join(", ", names[..^1]) + " or " + names[^1];
    }
}
