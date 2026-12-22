using System;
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

public partial class DataverseMetadataAuthoringService
{
    private async Task<AttributeMetadata> ReadColumnForUpdateAsync(RetrieveAttributeRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Retain the existing direct column-read acquisition classification.
        await using var client = await _connectionPool.GetClientAsync(cancellationToken: ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var response = await client.ExecuteAsync(request, ct).ConfigureAwait(false);
            return (response as RetrieveAttributeResponse)?.AttributeMetadata
                ?? throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, "Could not read the column metadata.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException and not MetadataValidationException)
        {
            throw NormalizeColumnLabelSdkFailure(ex, "Could not read the column metadata.");
        }
    }

    private static bool IsFiniteLabelOnlyColumn(AttributeMetadata attribute)
    {
        var type = attribute.GetType();
        return type == typeof(StateAttributeMetadata) || type == typeof(StatusAttributeMetadata)
            || type == typeof(UniqueIdentifierAttributeMetadata)
            || (type == typeof(AttributeMetadata) && attribute.IsPrimaryId == false &&
                (attribute.AttributeType == AttributeTypeCode.Uniqueidentifier ||
                 AttributeTypeDisplayName.UniqueidentifierType.Equals(attribute.AttributeTypeName)));
    }

    private async Task UpdateFiniteColumnLabelsAsync(
        UpdateColumnRequest request, AttributeMetadata source, int lcid, IMetadataAuthoringProgressReporter? reporter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateFiniteColumnLabels(request, source);

        if (source is UniqueIdentifierAttributeMetadata && source.IsPrimaryId == true)
            await ValidateConcretePrimaryIdLabelsAsync(request, source, ct).ConfigureAwait(false);

        // Construct the exact reviewed SDK type. Do not carry retrieved translations,
        // option values/defaults, managed properties or unrelated column settings.
        AttributeMetadata fresh = source.GetType() == typeof(StateAttributeMetadata) ? new StateAttributeMetadata()
            : source.GetType() == typeof(StatusAttributeMetadata) ? new StatusAttributeMetadata()
            : source.GetType() == typeof(UniqueIdentifierAttributeMetadata) ? new UniqueIdentifierAttributeMetadata()
            : new AttributeMetadata();
        fresh.LogicalName = source.LogicalName;
        fresh.SchemaName = source.SchemaName;
        fresh.MetadataId = source.MetadataId;
        if (request.DisplayName != null) fresh.DisplayName = new Label(request.DisplayName, lcid);
        if (request.Description != null) fresh.Description = new Label(request.Description, lcid);

        reporter?.ReportPhase("Updating column", source.LogicalName);
        ct.ThrowIfCancellationRequested();
        try
        {
            await SendWriteAsync(new UpdateAttributeRequest
            {
                EntityName = source.EntityLogicalName,
                Attribute = fresh,
                MergeLabels = true,
                SolutionUniqueName = request.SolutionUniqueName
            }, ColumnUpdate(request), () => _cacheProvider?.InvalidateEntity(source.EntityLogicalName), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException and not MetadataValidationException)
        {
            throw NormalizeColumnLabelSdkFailure(ex, "Could not complete the column label operation.");
        }

        // The SDK acknowledged the update; never replay it. The label is written from here on: a cancellation between
        // this acknowledgement and the end of the read-back is reported by the read-back as MetadataAuthoring.WriteNotConfirmed
        // (written, not confirmed), as on the typed path. A cancellation of the publish after the label was confirmed
        // is MetadataAuthoring.PublishNotCompleted (#1761); once the label is confirmed and no publish was requested, or the publish
        // completed, the update has succeeded and a later cancellation does not undo that report.
        var labelsConfirmed = await ConfirmColumnUpdateAsync(request, lcid, ct).ConfigureAwait(false);
        if (request.Publish)
            await PublishAfterWriteAsync(source.EntityLogicalName, WithConfirmedLabels(ColumnUpdatedText(request), labelsConfirmed), ct,
                MetadataErrorCodes.SdkOperationFailed).ConfigureAwait(false);

        reporter?.ReportInfo(request.Publish
            ? $"Column '{source.LogicalName}' updated on '{source.EntityLogicalName}' and published."
            : $"Column '{source.LogicalName}' updated on '{source.EntityLogicalName}'. Changes must be published to take effect.");
        _logger?.LogInformation("Updated column {Column} on {Entity}", source.LogicalName, source.EntityLogicalName);
    }

    /// <summary>
    /// Confirms the required level the column must have and any requested labels with one as-if-published read before publication.
    /// </summary>
    private async Task<bool> ConfirmColumnUpdateAsync(UpdateColumnRequest request, int lcid, CancellationToken ct,
        AttributeRequiredLevel? expectedLevel = null)
    {
        LabelExpectation<AttributeMetadata>[] labels =
        [
            new("display name", request.DisplayName, a => a.DisplayName),
            new("description", request.Description, a => a.Description)
        ];
        var sent = labels.Where(label => label.Expected != null).ToArray();
        if (sent.Length == 0 && expectedLevel == null)
            return false;

        var parts = sent.Select(label => label.Noun);
        if (expectedLevel.HasValue)
            parts = parts.Append("required level");
        var written = ColumnUpdatedText(request);
        var notPublished = request.Publish ? " Publication (--publish) was not attempted." : "";
        var stored = await ReadCommittedWriteAsync("column", written, string.Join(" and ", parts), notPublished,
            confirmation => ReadColumnForConfirmationAsync(request.EntityLogicalName, request.ColumnLogicalName, confirmation), ct).ConfigureAwait(false);
        if (expectedLevel.HasValue && stored.RequiredLevel?.Value != expectedLevel)
            throw new PpdsException(MetadataErrorCodes.WriteNotConfirmed,
                $"The {(request.RequiredLevel != null ? "requested" : "previous")} required level for column '{request.ColumnLogicalName}' on '{request.EntityLogicalName}' was {expectedLevel}. " +
                $"Dataverse has {stored.RequiredLevel?.Value.ToString() ?? "no reported required level"}. Any other supplied settings were sent. Nothing was published.");
        if (sent.Length > 0)
            VerifyStoredLabels("column", written, notPublished, lcid, stored, sent);
        return sent.Length > 0;
    }

    private static string ColumnUpdatedText(UpdateColumnRequest request)
        => $"Column '{request.ColumnLogicalName}' was updated on '{request.EntityLogicalName}'.";

    private static MetadataWrite ColumnUpdate(UpdateColumnRequest request)
        => new($"Updating column '{request.ColumnLogicalName}' on '{request.EntityLogicalName}'", "updated",
            "Check the column before trying again.", PublishRequested: request.Publish);

    private static void ValidateFiniteColumnLabels(UpdateColumnRequest request, AttributeMetadata source)
    {
        if (request.DisplayName == null && request.Description == null)
            throw new MetadataValidationException(MetadataErrorCodes.InvalidConstraint,
                "A column label update requires a display name or description.");
        if (request is not
            {
                RequiredLevel: null, MaxLength: null, MinValue: null, MaxValue: null, Precision: null,
                Format: null, IsAuditEnabled: null, IsSecured: null, IsValidForAdvancedFind: null, AutoNumberFormat: null
            })
            throw new MetadataValidationException(MetadataErrorCodes.InvalidConstraint,
                "This column update supports only the display name and description. Remove the other column settings.");

        if (!IsColumnLabelIdentifier(source.EntityLogicalName) ||
            !string.Equals(source.EntityLogicalName, request.EntityLogicalName, StringComparison.OrdinalIgnoreCase))
            throw ColumnLabelIdentityError("The column metadata does not identify the requested table.", "EntityLogicalName");
        if (!IsColumnLabelIdentifier(source.LogicalName) ||
            !string.Equals(source.LogicalName, request.ColumnLogicalName, StringComparison.OrdinalIgnoreCase))
            throw ColumnLabelIdentityError("The column metadata does not identify the requested column.", "ColumnLogicalName");
        if (!IsColumnLabelIdentifier(source.SchemaName) ||
            !string.Equals(source.SchemaName, source.LogicalName, StringComparison.OrdinalIgnoreCase))
            throw ColumnLabelIdentityError("The column metadata does not contain a valid canonical schema name.", "SchemaName");
        if (!source.MetadataId.HasValue || source.MetadataId.Value == Guid.Empty)
            throw ColumnLabelIdentityError("The column metadata does not contain a nonempty metadata ID.", "MetadataId");

        var type = source.GetType();
        var expectedCode = type == typeof(StateAttributeMetadata) ? AttributeTypeCode.State
            : type == typeof(StatusAttributeMetadata) ? AttributeTypeCode.Status : AttributeTypeCode.Uniqueidentifier;
        var expectedName = type == typeof(StateAttributeMetadata) ? AttributeTypeDisplayName.StateType
            : type == typeof(StatusAttributeMetadata) ? AttributeTypeDisplayName.StatusType : AttributeTypeDisplayName.UniqueidentifierType;
        if (source.AttributeType != expectedCode || !expectedName.Equals(source.AttributeTypeName) ||
            (expectedCode == AttributeTypeCode.Uniqueidentifier && !source.IsPrimaryId.HasValue))
            throw ColumnLabelIdentityError("The column metadata does not contain a consistent reviewed column type.", "ColumnType");

        if (source.IsCustomizable?.Value == false)
            throw ColumnLabelIdentityError("The column's customization metadata denies this label update.", "IsCustomizable");
        if (request.DisplayName != null && source.IsRenameable?.Value == false)
            throw ColumnLabelIdentityError("The column's rename metadata denies a display name update.", "IsRenameable");
        // Unknown managed editability remains server-authoritative. Neither the
        // IsManaged flag nor record-data IsValidForUpdate is a metadata permission.
    }

    private async Task ValidateConcretePrimaryIdLabelsAsync(UpdateColumnRequest request, AttributeMetadata source, CancellationToken ct)
    {
        var response = await ExecuteColumnLabelRequestAsync(new RetrieveEntityRequest
        {
            LogicalName = source.EntityLogicalName,
            EntityFilters = EntityFilters.Entity
        }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var table = (response as RetrieveEntityResponse)?.EntityMetadata;
        if (table == null || !IsColumnLabelIdentifier(table.LogicalName) ||
            !string.Equals(table.LogicalName, source.EntityLogicalName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(table.LogicalName, request.EntityLogicalName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(table.PrimaryIdAttribute, source.LogicalName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(table.PrimaryIdAttribute, request.ColumnLogicalName, StringComparison.OrdinalIgnoreCase))
            throw ColumnLabelIdentityError("Table metadata does not identify the requested column as its primary ID.", "ColumnLogicalName");
    }

    private async Task<OrganizationResponse> ExecuteColumnLabelRequestAsync(OrganizationRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var client = await GetMetadataClientAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await client.ExecuteAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException and not MetadataValidationException)
        {
            throw NormalizeColumnLabelSdkFailure(ex, "Could not complete the column label operation.");
        }
    }

    private static PpdsException NormalizeColumnLabelSdkFailure(Exception ex, string userMessage)
    {
        // Retain only the existing mapper's classification. Provider message/target
        // stay out of the public exception; the original diagnostic is the cause.
        var (mapped, exitCode) = ExceptionMapper.MapWithExitCode(ex);
        if (exitCode == ExitCodes.AuthError)
            return new PpdsAuthException(mapped.Code, userMessage, ex)
            {
                RequiresReauthentication = ex is PPDS.Dataverse.Resilience.DataverseAuthenticationException { RequiresReauthentication: true }
            };

        var code = exitCode == ExitCodes.ConnectionError ? mapped.Code : MetadataErrorCodes.SdkOperationFailed;
        return new PpdsException(code, userMessage, ex);
    }

    private static MetadataValidationException ColumnLabelIdentityError(string message, string field)
        => new(MetadataErrorCodes.InvalidConstraint, message, field);

    private static bool IsColumnLabelIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || !char.IsAsciiLetter(value[0])) return false;
        foreach (var character in value)
            if (!char.IsAsciiLetterOrDigit(character) && character != '_') return false;
        return true;
    }
}
