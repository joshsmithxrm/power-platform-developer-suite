using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata.Authoring;

namespace PPDS.Cli.Services.Metadata.Authoring;

/// <summary>
/// Read-back of committed label (and colour) writes. Dataverse can acknowledge a label write without storing it (on an
/// organisation whose base language is 1036, a 1033 label on UpdateOptionSet, and in one probe on UpdateOptionValue, was
/// accepted and not stored; a later replay of UpdateOptionValue was rejected with 0x80044195 instead), so
/// every write that sends a label is followed by one as-if-published read of the target, after the caches are
/// invalidated and before any publish, and the base-language text must equal what was sent (exact, ordinal). An empty
/// requested text is confirmed by an empty or absent base-language label. A mismatch or a failed read raises
/// <see cref="MetadataErrorCodes.WriteNotConfirmed"/>, saying what was written and that publishing was not attempted.
/// Option writes confirm label, description and colour with the same single read.
/// </summary>
public partial class DataverseMetadataAuthoringService
{
    /// <summary>
    /// Tracks one confirmation or publish after a committed write. A lease alone does not mean a
    /// request was sent. Once handed to the client, cancellation cannot rule out server execution.
    /// </summary>
    private sealed class PostWriteRequest(CancellationToken token)
    {
        public CancellationToken Token => token;
        public bool Sent { get; private set; }

        public void BeforeSend()
        {
            token.ThrowIfCancellationRequested();
            Sent = true;
        }
    }

    /// <summary>One label to confirm: what it is called, the text that was sent, and where it is on the read target.</summary>
    private readonly record struct LabelExpectation<T>(string Noun, string? Expected, Func<T, Label?> Select);

    /// <summary>One option colour to confirm. Only colours that were sent are expected.</summary>
    private readonly record struct ColorExpectation<T>(string Noun, string Expected, Func<T, string?> Select);

    /// <summary>
    /// Reads <paramref name="target"/> once and confirms every expectation whose text was sent. Sends nothing when no
    /// label was sent.
    /// </summary>
    /// <returns>True when a label was sent and confirmed; false when no label was sent.</returns>
    private Task<bool> ConfirmLabelsAsync<T>(
        string targetNoun, string written, bool publishRequested, int baseLanguage,
        Func<PostWriteRequest, Task<T>> target, CancellationToken ct, params LabelExpectation<T>[] labels)
        => ConfirmLabelsAndColorsAsync(targetNoun, written, publishRequested, baseLanguage, target, labels, [], ct);

    /// <summary>As <see cref="ConfirmLabelsAsync"/>, and confirms the option colours that were sent with the same read (#1763).</summary>
    private async Task<bool> ConfirmLabelsAndColorsAsync<T>(
        string targetNoun, string written, bool publishRequested, int baseLanguage,
        Func<PostWriteRequest, Task<T>> target, LabelExpectation<T>[] labels, ColorExpectation<T>[] colors, CancellationToken ct)
    {
        var sent = labels.Where(l => l.Expected != null).ToArray();
        if (sent.Length == 0 && colors.Length == 0)
            return false;

        var notPublished = publishRequested ? " Publication (--publish) was not attempted." : "";
        var parts = string.Join(" and ", sent.Select(l => l.Noun).Concat(colors.Select(c => $"{c.Noun} '{c.Expected}'")));
        var read = await ReadCommittedWriteAsync(targetNoun, written, parts, notPublished, target, ct).ConfigureAwait(false);
        VerifyStoredLabels(targetNoun, written, notPublished, baseLanguage, read, sent, colors);
        return true;
    }

    private static async Task<T> ReadCommittedWriteAsync<T>(string targetNoun, string written, string parts, string notPublished,
        Func<PostWriteRequest, Task<T>> target, CancellationToken ct)
    {
        var confirmation = new PostWriteRequest(ct);
        try
        {
            // The write is committed: a cancellation from here on is "written, not confirmed", never a bare cancellation.
            ct.ThrowIfCancellationRequested();
            return await target(confirmation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new PpdsException(MetadataErrorCodes.WriteNotConfirmed,
                $"{written} Its {parts} could not be confirmed: {ConfirmationReadFailure(ex, confirmation.Sent)}.{notPublished} " +
                $"Check the {targetNoun} before re-running the command.",
                ReauthenticationContext(ex), ex);
        }
    }

    private void VerifyStoredLabels<T>(string targetNoun, string written, string notPublished, int baseLanguage, T read,
        LabelExpectation<T>[] sent, ColorExpectation<T>[]? colors = null)
    {
        var mismatches = sent
            .Select(l => (l.Noun, l.Expected!, Stored: BaseText(l.Select(read), baseLanguage)))
            .Where(l => !BaseTextMatches(l.Stored, l.Item2))
            .Select(l => $"{l.Noun}: requested '{l.Item2}' (LCID {baseLanguage}), stored '{l.Stored ?? "none"}'")
            .Concat((colors ?? []).Select(c => (c.Noun, c.Expected, Stored: c.Select(read)))
                .Where(c => !ColorsMatch(c.Stored, c.Expected))
                .Select(c => $"{c.Noun}: requested '{c.Expected}', stored '{c.Stored ?? "none"}'"))
            .ToList();
        if (mismatches.Count > 0)
            throw new PpdsException(MetadataErrorCodes.WriteNotConfirmed,
                $"{written} Dataverse did not store its {string.Join("; its ", mismatches)}.{notPublished} Check the {targetNoun} before re-running the command.");
        _logger?.LogInformation("Confirmed {Count} label(s) on {Target}", sent.Length, targetNoun);
    }

    /// <summary>
    /// Reads the cascade settings Dataverse stored for a created relationship. It can store another value than the one
    /// sent: Merge is always Cascade when rows of the referenced table can be merged (#1942). A setting the caller gave
    /// that was not stored is <c>MetadataAuthoring.WriteNotConfirmed</c>.
    /// </summary>
    private async Task<Dictionary<string, CascadeBehavior>> ConfirmCascadeAsync(
        string schemaName, IReadOnlyDictionary<string, CascadeBehavior> given, CancellationToken ct)
    {
        var written = $"1:N relationship '{schemaName}' was created.";
        var stored = await ReadCommittedWriteAsync("relationship", written, "cascade settings", "",
            confirmation => ReadForConfirmationAsync(new RetrieveRelationshipRequest { Name = schemaName, RetrieveAsIfPublished = true },
                r => ReadCascade((r as RetrieveRelationshipResponse)?.RelationshipMetadata), $"relationship '{schemaName}'", confirmation), ct).ConfigureAwait(false);

        var mismatches = given.Where(g => stored[g.Key] != g.Value)
            .Select(g => $"cascade {g.Key}: requested '{g.Value}', stored '{stored[g.Key]}'").ToList();
        if (mismatches.Count > 0)
            throw new PpdsException(MetadataErrorCodes.WriteNotConfirmed,
                $"{written} Dataverse did not store its {string.Join("; its ", mismatches)}. Check the relationship before re-running the command.");
        return stored;
    }

    /// <summary>The six cascade settings, or null when the response does not carry all of them.</summary>
    private static Dictionary<string, CascadeBehavior>? ReadCascade(RelationshipMetadataBase? relationship)
    {
        if ((relationship as OneToManyRelationshipMetadata)?.CascadeConfiguration is not { } configuration)
            return null;
        var settings = new Dictionary<string, CascadeBehavior>(StringComparer.Ordinal);
        foreach (var (name, read, _) in CascadeSettingAccessors)
        {
            if (read(configuration) is not { } raw || ToCascadeBehavior(raw) is not { } value)
                return null;
            settings[name] = value;
        }

        return settings;
    }

    /// <summary>
    /// Confirms an option write (global option, local option, status reason or state value) with one as-if-published
    /// read: the base-language label and description when sent, and the colour when sent. Sends nothing when none was sent.
    /// Every failure from here on is <c>MetadataAuthoring.WriteNotConfirmed</c> naming what was committed and, when publication was
    /// requested, that it was not attempted; the original failure is the inner exception. A value Dataverse accepted but did
    /// not store can therefore never be reported as applied (#1234), and a caller can tell "written but not confirmed" from
    /// <c>MetadataAuthoring.SdkOperationFailed</c> (the request itself failed). When the read failed because the sign-in expired,
    /// <c>Context["requiresReauthentication"]</c> is true. The colour rides on the write as the message's <c>Color</c>
    /// parameter (see <see cref="WithColor"/>; docs/design/metadata-changes.md, "Check what was stored").
    /// </summary>
    private async Task ConfirmOptionWriteAsync(
        string? optionSetName, string? entityLogicalName, string? attributeLogicalName, int value, int baseLanguage,
        string? label, string? description, string? color, string written, bool publishRequested, CancellationToken ct)
    {
        var hasColor = !string.IsNullOrEmpty(color);
        if (label == null && description == null && !hasColor)
            return;

        var notPublished = publishRequested ? " Publication (--publish) was not attempted." : "";
        var parts = new List<string>();
        if (label != null) parts.Add("label");
        if (description != null) parts.Add("description");
        if (hasColor) parts.Add($"color '{color}'");

        OptionMetadata stored;
        var confirmation = new PostWriteRequest(ct);
        try
        {
            ct.ThrowIfCancellationRequested(); // committed: a cancellation from here on is "written, not confirmed"
            stored = await ReadStoredOptionAsync(optionSetName, entityLogicalName, attributeLogicalName, value, confirmation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Only fixed, service-authored text is quoted: PPDS errors carry no provider diagnostics in their message.
            throw new PpdsException(MetadataErrorCodes.WriteNotConfirmed,
                $"{written} Its {string.Join(" and ", parts)} could not be confirmed: {ConfirmationReadFailure(ex, confirmation.Sent)}.{notPublished} Check the option before re-running the command.",
                ReauthenticationContext(ex), ex);
        }

        var mismatches = new List<string>();
        if (label != null && BaseText(stored.Label, baseLanguage) is var storedLabel && !BaseTextMatches(storedLabel, label))
            mismatches.Add($"label: requested '{label}' (LCID {baseLanguage}), stored '{storedLabel ?? "none"}'");
        if (description != null && BaseText(stored.Description, baseLanguage) is var storedDescription && !BaseTextMatches(storedDescription, description))
            mismatches.Add($"description: requested '{description}' (LCID {baseLanguage}), stored '{storedDescription ?? "none"}'");
        if (hasColor && !ColorsMatch(stored.Color, color!))
            mismatches.Add($"color: requested '{color}', stored '{stored.Color ?? "none"}'");
        if (mismatches.Count > 0)
            throw new PpdsException(MetadataErrorCodes.WriteNotConfirmed,
                $"{written} Dataverse did not store its {string.Join("; its ", mismatches)}.{notPublished} Check the option before re-running the command.");
        _logger?.LogInformation("Confirmed {Parts} on option {Value}", string.Join(", ", parts), value);
    }

    /// <summary>The base-language text of <paramref name="label"/>, or null when it has no base-language label.</summary>
    private static string? BaseText(Label? label, int baseLanguage)
        => label?.LocalizedLabels?.FirstOrDefault(l => l.LanguageCode == baseLanguage)?.Label;

    /// <summary>Exact (ordinal) match; an empty requested text is matched by an empty or absent label.</summary>
    private static bool BaseTextMatches(string? stored, string requested)
        => requested.Length == 0 ? string.IsNullOrEmpty(stored) : string.Equals(stored, requested, StringComparison.Ordinal);

    /// <summary>
    /// Why the confirmation failed. <paramref name="readSent"/> is false when the operation was cancelled after the write
    /// was acknowledged and before the confirmation read started (#1761): no read was sent, so none is said to be cancelled.
    /// </summary>
    private static string ConfirmationReadFailure(Exception ex, bool readSent) => ex switch
    {
        OperationCanceledException when !readSent => "the operation was cancelled before the confirmation read was sent, so the confirmation did not run",
        TaskCanceledException => "the read timed out or was cancelled",
        OperationCanceledException => "the read was cancelled",
        // #1759: a PpdsNotFoundException here (the choice vanished between the write and the read-back) is quoted as
        // "Global choice 'x' not found". That is accurate, and the prefix already says the write was sent but not
        // confirmed (MetadataAuthoring.WriteNotConfirmed, exit 2), which is the right classification for a committed write.
        PpdsException or MetadataValidationException => ex.Message.TrimEnd('.'),
        _ => "the read failed"
    };

    /// <summary>Reads one table's entity-level metadata as-if-published, to confirm a label write.</summary>
    private Task<EntityMetadata> ReadTableForConfirmationAsync(string entityLogicalName, PostWriteRequest confirmation)
        => ReadForConfirmationAsync(new RetrieveEntityRequest { LogicalName = entityLogicalName, EntityFilters = EntityFilters.Entity, RetrieveAsIfPublished = true },
            r => (r as RetrieveEntityResponse)?.EntityMetadata, $"table '{entityLogicalName}'", confirmation);

    /// <summary>Reads one column as-if-published, to confirm a label write.</summary>
    private Task<AttributeMetadata> ReadColumnForConfirmationAsync(string entityLogicalName, string columnLogicalName, PostWriteRequest confirmation)
        => ReadForConfirmationAsync(new RetrieveAttributeRequest { EntityLogicalName = entityLogicalName, LogicalName = columnLogicalName, RetrieveAsIfPublished = true },
            r => (r as RetrieveAttributeResponse)?.AttributeMetadata, $"column '{entityLogicalName}.{columnLogicalName}'", confirmation);

    /// <summary>Reads one global choice under its stored name as-if-published, to confirm a label write.</summary>
    private Task<OptionSetMetadataBase> ReadChoiceForConfirmationAsync(string name, PostWriteRequest confirmation)
        => ReadForConfirmationAsync(new RetrieveOptionSetRequest { Name = name, RetrieveAsIfPublished = true },
            r => (r as RetrieveOptionSetResponse)?.OptionSetMetadata, $"global choice '{name}'", confirmation);

    /// <summary>
    /// Reads a created global choice as-if-published by the caller's spelling of its name when the create returned no id
    /// (#1761). The name is resolved to its stored spelling the same way the other global choice reads are (#1535): the
    /// exact spelling first, then a single stored case variant, so a name Dataverse stored in lower case is still found.
    /// </summary>
    private async Task<OptionSetMetadataBase> ReadCreatedChoiceByNameForConfirmationAsync(string name, PostWriteRequest confirmation)
    {
        var (stored, response) = await RetrieveGlobalChoiceAsync(name, nameof(CreateGlobalChoiceRequest.SchemaName), retrieveAsIfPublished: true, confirmation.Token, confirmation)
            .ConfigureAwait(false);
        return response?.OptionSetMetadata
            ?? throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, $"Dataverse returned no metadata for global choice '{stored}'.");
    }

    private async Task<T> ReadForConfirmationAsync<T>(OrganizationRequest request, Func<OrganizationResponse, T?> pick, string what, PostWriteRequest confirmation)
        where T : class
    {
        OrganizationResponse response;
        await using (var lease = await GetSendingLeaseAsync(confirmation.Token).ConfigureAwait(false))
        {
            try
            {
                confirmation.BeforeSend();
                response = await lease.SendAsync(client => client.ExecuteAsync(request, confirmation.Token), confirmation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not PpdsException and not MetadataValidationException)
            {
                throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, $"Failed to read {what} to confirm the write.", ex);
            }
        }

        return pick(response) ?? throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, $"Dataverse returned no metadata for {what}.");
    }
}
