using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Metadata.Authoring;

public partial class DataverseMetadataAuthoringService
{
    /// <summary>
    /// Updates a column through the Web API: reads its whole definition, changes the requested settings in it and puts it
    /// back in one request, so the settings are applied together or not at all.
    /// <para>
    /// The organization service cannot do this. It accepts <c>UpdateAttributeRequest</c> with a required level and ignores
    /// the level (#2272), and on a file column it resets the level to None whatever setting is updated (#2247).
    /// </para>
    /// </summary>
    /// <param name="request">The caller's request: which settings were given.</param>
    /// <param name="existing">The column as read, for its type and names.</param>
    /// <param name="update">The parsed values of the given settings, as for the organization service.</param>
    /// <param name="requiredLevel">The level to set, or null to keep the one in the definition.</param>
    /// <param name="baseLanguage">The language of the given labels.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task PutColumnDefinitionAsync(UpdateColumnRequest request, AttributeMetadata existing, AttributeMetadata update,
        AttributeRequiredLevel? requiredLevel, int baseLanguage, CancellationToken ct)
    {
        // The Web API names the column types as the SDK classes are named.
        var path = $"EntityDefinitions(LogicalName='{WebApiKey(existing.EntityLogicalName ?? request.EntityLogicalName)}')" +
            $"/Attributes(LogicalName='{WebApiKey(existing.LogicalName)}')/Microsoft.Dynamics.CRM.{update.GetType().Name}";

        await using var client = await _connectionPool.GetClientAsync(cancellationToken: ct).ConfigureAwait(false);
        var definition = await ReadColumnDefinitionAsync(client, path, existing.LogicalName, ct).ConfigureAwait(false);
        ApplyGivenSettings(definition, request, update, requiredLevel, baseLanguage);

        ct.ThrowIfCancellationRequested();
        try
        {
            await client.SendWebApiAsync(HttpMethod.Put, path, definition.ToJsonString(), new Dictionary<string, string>
            {
                // The definition carries only base-language text for a given label. Preserve other translations.
                ["MSCRM.MergeLabels"] = "true",
                ["MSCRM.SolutionUniqueName"] = request.SolutionUniqueName
            }, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status && (int)status < 500)
        {
            throw NormalizeColumnLabelSdkFailure(ex, $"The column update was refused with HTTP status {(int)status} and no reason from Dataverse. Nothing was changed.");
        }
        catch (Exception ex) when (IsIndeterminate(ex) || ex is HttpRequestException)
        {
            // Sent, and no answer from Dataverse itself: it may have been carried out.
            _cacheProvider?.InvalidateEntity(request.EntityLogicalName);
            var interruption = ex is TimeoutException ? "timed out"
                : IsIndeterminate(ex) ? Interruption(ex) : "failed without an answer from Dataverse";
            throw NormalizeColumnLabelSdkFailure(ex,
                $"The update of column '{request.ColumnLogicalName}' on '{request.EntityLogicalName}' {interruption}, so the column may already have changed. Nothing was published. Check the column before trying again.");
        }
    }

    private static async Task<JsonObject> ReadColumnDefinitionAsync(IPooledClient client, string path, string logicalName, CancellationToken ct)
    {
        const string failure = "Could not read the column definition. Nothing was changed.";
        JsonObject? definition;
        try
        {
            // Strong: the write puts back what this read returns, so it must not come from a cache that is behind.
            var json = await client.SendWebApiAsync(HttpMethod.Get, path, null,
                new Dictionary<string, string> { ["Consistency"] = "Strong" }, ct).ConfigureAwait(false);
            definition = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException ex)
        {
            throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, failure, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
        {
            throw NormalizeColumnLabelSdkFailure(ex, failure);
        }

        // A body that is not this column's definition must never be put back.
        if (definition?["LogicalName"] is not JsonValue name || !name.TryGetValue<string>(out var text)
            || !string.Equals(text, logicalName, StringComparison.OrdinalIgnoreCase)
            || definition["RequiredLevel"] is not JsonObject)
            throw new PpdsException(MetadataErrorCodes.SdkOperationFailed, failure);
        return definition;
    }

    private static void ApplyGivenSettings(JsonObject definition, UpdateColumnRequest request, AttributeMetadata update,
        AttributeRequiredLevel? requiredLevel, int baseLanguage)
    {
        if (requiredLevel.HasValue) SetValue(definition, "RequiredLevel", requiredLevel.Value.ToString());
        if (request.DisplayName != null) definition["DisplayName"] = LabelNode(request.DisplayName, baseLanguage);
        if (request.Description != null) definition["Description"] = LabelNode(request.Description, baseLanguage);
        if (request.IsAuditEnabled.HasValue) SetValue(definition, "IsAuditEnabled", request.IsAuditEnabled.Value);
        if (request.IsValidForAdvancedFind.HasValue) SetValue(definition, "IsValidForAdvancedFind", request.IsValidForAdvancedFind.Value);
        if (request.IsSecured.HasValue) definition["IsSecured"] = request.IsSecured.Value;

        // The same settings per type as ApplyTypeSpecificUpdates, which parsed them into the update.
        var length = request.MaxLength.HasValue;
        var min = request.MinValue.HasValue;
        var max = request.MaxValue.HasValue;
        var precision = request.Precision.HasValue;
        var format = request.Format != null;
        switch (update)
        {
            case StringAttributeMetadata a:
                if (length) definition["MaxLength"] = a.MaxLength;
                // The older Format setting follows FormatName, whatever the definition says.
                if (format) SetValue(definition, "FormatName", a.FormatName!.Value);
                if (request.AutoNumberFormat != null) definition["AutoNumberFormat"] = a.AutoNumberFormat;
                break;
            case MemoAttributeMetadata a:
                if (length) definition["MaxLength"] = a.MaxLength;
                break;
            case IntegerAttributeMetadata a:
                if (min) definition["MinValue"] = a.MinValue;
                if (max) definition["MaxValue"] = a.MaxValue;
                if (format) definition["Format"] = a.Format.ToString();
                break;
            case DecimalAttributeMetadata a:
                if (min) definition["MinValue"] = a.MinValue;
                if (max) definition["MaxValue"] = a.MaxValue;
                if (precision) definition["Precision"] = a.Precision;
                break;
            case DoubleAttributeMetadata a:
                if (min) definition["MinValue"] = a.MinValue;
                if (max) definition["MaxValue"] = a.MaxValue;
                if (precision) definition["Precision"] = a.Precision;
                break;
            case MoneyAttributeMetadata a:
                if (min) definition["MinValue"] = a.MinValue;
                if (max) definition["MaxValue"] = a.MaxValue;
                if (precision) definition["Precision"] = a.Precision;
                break;
            case DateTimeAttributeMetadata a:
                if (format) definition["Format"] = a.Format.ToString();
                break;
        }
    }

    /// <summary>Sets <c>Value</c> inside a complex setting and keeps what else it holds, such as CanBeChanged.</summary>
    private static void SetValue(JsonObject definition, string setting, JsonNode value)
    {
        if (definition[setting] is JsonObject current)
            current["Value"] = value;
        else
            definition[setting] = new JsonObject { ["Value"] = value };
    }

    private static JsonObject LabelNode(string text, int language) => new()
    {
        ["LocalizedLabels"] = new JsonArray(new JsonObject { ["Label"] = text, ["LanguageCode"] = language })
    };

    /// <summary>A string key inside a Web API path: quotes doubled, then escaped for the URL.</summary>
    private static string WebApiKey(string value) => Uri.EscapeDataString(value.Replace("'", "''", StringComparison.Ordinal));
}
