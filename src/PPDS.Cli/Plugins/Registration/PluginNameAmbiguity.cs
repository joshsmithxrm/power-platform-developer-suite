using PPDS.Cli.Infrastructure.Errors;

namespace PPDS.Cli.Plugins.Registration;

/// <summary>
/// Builds the refusal for a plug-in registration name that matched more than one record: steps and images
/// (GH #1714), and assemblies, plug-in types, packages and service endpoints (GH #2018). Shared by the
/// registration services and the MCP <c>ppds_plugins_get</c> tool so every surface reports it the same way.
/// </summary>
public static class PluginNameAmbiguity
{
    /// <summary>The most candidates listed in the message and in <see cref="PpdsException.Context"/>.</summary>
    public const int MaxListedCandidates = 20;

    /// <summary>Context key holding the listed candidate ids, comma-separated, in the order of the message.</summary>
    public const string CandidateIdsKey = "candidateIds";

    /// <summary>Context key holding the number of matching rows read (a lower bound when <see cref="MoreMatchesKey"/> is true).</summary>
    public const string MatchCountKey = "matchCount";

    /// <summary>Context key that is true when Dataverse reported more matching rows than were read.</summary>
    public const string MoreMatchesKey = "moreMatches";

    /// <summary>The default retry advice: give the id of one candidate instead of the name.</summary>
    public const string UseIdHint = "Use the id of the one you mean";

    /// <summary>
    /// Creates the <see cref="ErrorCodes.Validation.InvalidValue"/> exception for a name that matched several records.
    /// </summary>
    /// <param name="kind">The record kind as it starts the message, such as "Step", "Image", "Assembly" or "Plugin type".</param>
    /// <param name="name">The name the caller gave.</param>
    /// <param name="candidates">Each matching row read: its id and a short description (for example its version, assembly or parent step).</param>
    /// <param name="moreRecords">True when Dataverse reported more matching rows than the page that was read.</param>
    /// <param name="plural">The plural of <paramref name="kind"/> in lower case; defaults to <paramref name="kind"/> in lower case plus "s".</param>
    /// <param name="retryHint">The advice placed before the candidate list; defaults to <see cref="UseIdHint"/>.</param>
    public static PpdsException Create(
        string kind,
        string name,
        IReadOnlyCollection<(Guid Id, string Description)> candidates,
        bool moreRecords,
        string? plural = null,
        string? retryHint = null)
    {
        plural ??= kind.ToLowerInvariant() + "s";
        var listed = candidates.OrderBy(c => c.Id).Take(MaxListedCandidates).ToList();
        var notListed = candidates.Count - listed.Count;

        var count = moreRecords ? $"more than {candidates.Count}" : candidates.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var rest = notListed > 0 || moreRecords
            ? $"; and {(moreRecords ? "more than " : string.Empty)}{notListed} others"
            : string.Empty;

        // AGENTS.md keeps GUIDs out of UserMessage, but here the ids are the answer the user needs: issue #1714
        // requires the candidate ids so the user can retry with one (as FlowService and ModelDrivenAppService do).
        var message =
            $"{kind} name '{name}' is ambiguous: it matches {count} {plural}, so none was selected. " +
            $"{retryHint ?? UseIdHint}: {string.Join("; ", listed.Select(c => c.Description))}{rest}.";

        var context = new Dictionary<string, object>
        {
            [CandidateIdsKey] = string.Join(",", listed.Select(c => c.Id.ToString("D"))),
            [MatchCountKey] = candidates.Count,
            [MoreMatchesKey] = moreRecords
        };

        return new PpdsException(ErrorCodes.Validation.InvalidValue, message, context);
    }
}
