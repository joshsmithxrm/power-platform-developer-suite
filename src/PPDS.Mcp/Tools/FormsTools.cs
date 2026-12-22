using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Forms;
using PPDS.Mcp.Infrastructure;

namespace PPDS.Mcp.Tools;

/// <summary>Bounded form authoring through the shared application service.</summary>
[McpServerToolType]
public sealed class FormsTools(McpToolContext context) : McpToolBase(context)
{
    [McpServerTool(Name = "ppds_forms_list", ReadOnly = true)]
    [Description("List forms for a Dataverse table, including stable IDs, form types and managed status.")]
    public Task<FormListResult> ListAsync(
        [Description("Table logical name")] string entityLogicalName,
        CancellationToken cancellationToken = default)
        => InvokeAsync(async provider =>
        {
            var result = await provider.GetRequiredService<IFormService>().ListAsync(entityLogicalName, cancellationToken).ConfigureAwait(false);
            var target = provider.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl;
            return new FormListResult(target, entityLogicalName, result.Items, result.TotalCount);
        }, cancellationToken, (nameof(entityLogicalName), entityLogicalName));

    [McpServerTool(Name = "ppds_forms_get", ReadOnly = true)]
    [Description("Inspect a form by ID. Use unpublished=true to inspect its draft and obtain the fingerprint required before editing or publishing.")]
    public Task<FormGetResult> GetAsync(
        [Description("Table logical name")] string entityLogicalName,
        [Description("Stable form ID")] Guid formId,
        [Description("Read unpublished draft instead of published form")] bool unpublished = false,
        CancellationToken cancellationToken = default)
    {
        if (formId == Guid.Empty) throw new ArgumentException("A stable form ID is required.", nameof(formId));
        return InvokeAsync(async provider =>
        {
            var detail = await provider.GetRequiredService<IFormService>()
                .GetAsync(entityLogicalName, formId.ToString(), unpublished, cancellationToken).ConfigureAwait(false);
            return new FormGetResult(provider.GetRequiredService<IEnvironmentConfirmationService>().Context.EnvironmentUrl,
                entityLogicalName, detail);
        }, cancellationToken, (nameof(entityLogicalName), entityLogicalName));
    }

    [McpServerTool(Name = "ppds_forms_add_field", ReadOnly = false, Destructive = false)]
    [Description("Add one existing column to an existing Main-form section by stable IDs. Saves and verifies an unpublished draft; never publishes. Use dryRun=true for a write-free preview. Avoid simultaneous editors: a draft save after the final check can still be overwritten.")]
    public Task<FormAuthoringResult> AddFieldAsync(
        string entityLogicalName, Guid formId, Guid sectionId, string fieldLogicalName,
        [Description("Fingerprint from a fresh unpublished forms get")] string expectedDraftHash,
        string? solutionUniqueName = null, bool dryRun = false,
        [Description("Exact environment URL acknowledgement for the first protected mutation in this session")] string? confirmEnvironment = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
        => InvokeAsync(provider => provider.GetRequiredService<IFormService>().AddFieldDraftAsync(
            new AddFieldDraftRequest(entityLogicalName, formId, sectionId, fieldLogicalName, expectedDraftHash,
                solutionUniqueName, dryRun, confirmEnvironment),
            new McpFormProgressReporter(progress), cancellationToken),
            cancellationToken,
            // A dry run writes nothing and stays available in a read-only session (#1786).
            refuseWhenReadOnly: dryRun ? null : "Cannot add a form field: this MCP session is read-only.",
            (nameof(entityLogicalName), entityLogicalName),
            (nameof(fieldLogicalName), fieldLogicalName), (nameof(expectedDraftHash), expectedDraftHash));

    [McpServerTool(Name = "ppds_forms_publish", ReadOnly = false)]
    [Description("Publish ALL pending customizations for the selected table, including changes beyond the selected form. Requires confirmPublishEntity equal to the table logical name. Verifies only the selected form after entity-scoped publication.")]
    public Task<FormAuthoringResult> PublishAsync(
        string entityLogicalName, Guid formId, string expectedDraftHash,
        [Description("Exact table logical name acknowledging table-wide publication")] string confirmPublishEntity,
        [Description(ConfirmEnvironmentEveryCallDescription)] string? confirmEnvironment = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
        => InvokeAsync(async provider =>
        {
            // Table-wide publication writes every pending customization of the table, so a protected target needs
            // confirmEnvironment on every call, before the form service is reached (#1720, D6).
            await ConfirmEnvironmentEveryCallAsync(provider, "ppds_forms_publish", confirmEnvironment, cancellationToken).ConfigureAwait(false);
            return await provider.GetRequiredService<IFormService>().PublishFormEntityAsync(
                new PublishFormEntityRequest(entityLogicalName, formId, expectedDraftHash, confirmPublishEntity, confirmEnvironment),
                new McpFormProgressReporter(progress), cancellationToken).ConfigureAwait(false);
        },
            cancellationToken,
            refuseWhenReadOnly: "Cannot publish table customizations: this MCP session is read-only.",
            (nameof(entityLogicalName), entityLogicalName),
            (nameof(expectedDraftHash), expectedDraftHash), (nameof(confirmPublishEntity), confirmPublishEntity));

    private Task<T> InvokeAsync<T>(
        Func<ServiceProvider, Task<T>> action, CancellationToken ct, params (string name, object? value)[] required)
        => InvokeAsync(action, ct, refuseWhenReadOnly: null, required);

    // A writing call passes the refusal text: in a read-only session it is refused before any scope or connection,
    // with the same code as every other write tool (#1786).
    private async Task<T> InvokeAsync<T>(
        Func<ServiceProvider, Task<T>> action, CancellationToken ct, string? refuseWhenReadOnly,
        params (string name, object? value)[] required)
    {
        try
        {
            if (refuseWhenReadOnly is not null && Context.IsReadOnly)
                throw ReadOnlyRefusal(refuseWhenReadOnly);

            await using var provider = await CreateScopeAsync(ct, required).ConfigureAwait(false);
            return await action(provider).ConfigureAwait(false);
        }
        catch (PpdsException ex)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ArgumentException)
        {
            McpToolErrorHelper.ThrowStructuredError(ex);
            throw;
        }
    }

    private sealed class McpFormProgressReporter(IProgress<ProgressNotificationValue>? progress) : IProgressReporter
    {
        private int _step;
        private void Report(string message) => progress?.Report(new ProgressNotificationValue
            { Progress = Interlocked.Increment(ref _step), Message = message });
        public void ReportProgress(ProgressSnapshot snapshot) => Report(snapshot.StatusMessage ?? $"{snapshot.CurrentItem} of {snapshot.TotalItems}");
        public void ReportPhase(string phase, string? detail = null) => Report(detail is null ? phase : $"{phase}: {detail}");
        public void ReportWarning(string message) => Report(message);
        public void ReportInfo(string message) => Report(message);
    }
}

public sealed record FormListResult(string EnvironmentUrl, string EntityLogicalName, IReadOnlyList<FormInfo> Forms, int TotalCount);
public sealed record FormGetResult(string EnvironmentUrl, string EntityLogicalName, FormDetail? Form);

