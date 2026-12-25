using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Models;
using PPDS.Dataverse.Pooling;

namespace PPDS.Cli.Services.Forms;

/// <summary>
/// IDataverseConnectionPool-backed implementation of <see cref="IFormService"/>.
/// </summary>
public sealed partial class FormService : IFormService
{
    private readonly IDataverseConnectionPool _pool;
    private readonly IMetadataQueryService _metadataService;
    private readonly ILogger<FormService> _logger;
    private readonly IEnvironmentConfirmationService _confirmation;
    private readonly IOrganizationBaseLanguageProvider _language;

    private const int MainFormType = 2;
    private const int SystemFormComponentType = 60;

    public FormService(
        IDataverseConnectionPool pool,
        IMetadataQueryService metadataService,
        ILogger<FormService> logger,
        IEnvironmentConfirmationService? confirmation = null,
        IOrganizationBaseLanguageProvider? baseLanguage = null)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _confirmation = confirmation ?? MissingEnvironmentConfirmationService.Instance;
        _language = baseLanguage ?? new OrganizationBaseLanguageProvider(pool);
    }

    // ── Read ──────────────────────────────────────────────────────────────

    /// <summary>The fingerprint of a form's XML, which <c>forms get --unpublished</c> reports.</summary>
    public static string ComputeDraftHash(string xml)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(xml))).ToLowerInvariant();

    public async Task<ListResult<FormInfo>> ListAsync(string entityLogicalName, CancellationToken ct = default)
    {
        try
        {
            var query = new QueryExpression("systemform")
            {
                ColumnSet = new ColumnSet("formid", "name", "type", "ismanaged", "description"),
                Criteria = new FilterExpression(LogicalOperator.And)
            };
            query.Criteria.AddCondition("objecttypecode", ConditionOperator.Equal, entityLogicalName);

            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            var records = new List<Entity>();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                EntityCollection page;
                await using (var client = await _pool.GetClientAsync(cancellationToken: ct))
                    page = await client.RetrieveMultipleAsync(query, ct);
                records.AddRange(page.Entities);
                if (!page.MoreRecords) break;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }

            var items = records
                .Select(e => new FormInfo(
                    e.GetAttributeValue<Guid>("formid"),
                    e.GetAttributeValue<string>("name") ?? string.Empty,
                    e.GetAttributeValue<OptionSetValue>("type")?.Value ?? 0,
                    FormTypeName(e.GetAttributeValue<OptionSetValue>("type")?.Value ?? 0),
                    e.GetAttributeValue<bool>("ismanaged"),
                    e.GetAttributeValue<string>("description")))
                .ToList();

            return new ListResult<FormInfo>
            {
                Items = items,
                TotalCount = items.Count
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(FormErrorCodes.EntityNotFound,
                $"Failed to list forms for entity '{entityLogicalName}': {ex.Message}", ex);
        }
    }

    public async Task<FormDetail?> GetAsync(string entityLogicalName, string formName, bool unpublished = false, CancellationToken ct = default)
    {
        try
        {
            var (_, formXmlStr, formId, resolvedName, formType, isManaged, description, _) =
                await FetchFormRecordAsync(entityLogicalName, formName, requireMainForm: false, ct, unpublished: unpublished);

            if (formXmlStr is null) return null;

            var doc = XDocument.Parse(formXmlStr);
            var tabs = ParseTabs(doc, await _language.GetBaseLanguageAsync(ct));

            return new FormDetail(
                formId,
                resolvedName,
                formType,
                FormTypeName(formType),
                isManaged,
                description,
                tabs,
                formXmlStr,
                unpublished ? ComputeDraftHash(formXmlStr) : null,
                unpublished ? "unpublished" : "published");
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Failed to get form '{formName}' for entity '{entityLogicalName}': {ex.Message}", ex);
        }
    }

    // ── Set XML ───────────────────────────────────────────────────────────

    public async Task SetFormXmlAsync(SetFormXmlRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, _, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: false, ct, requireCustomizable: true);

            reporter?.ReportPhase("Validating", "Validating form XML");
            var doc = XDocument.Parse(request.FormXml);
            ReportWarnings(FormXmlValidator.Validate(doc), reporter);

            reporter?.ReportPhase("Writing", "Updating systemform record");
            await SubmitFormXmlAsync(request.FormXml, formId, versions, ct);

            await ApplyRequestedSideEffectsAsync(formId, entityLogicalName, request.SolutionUniqueName, request.Publish, formXmlWritten: true, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to set form XML for '{request.FormName}'", ex);
        }
    }

    // ── Tab management ────────────────────────────────────────────────────

    public async Task<TabResult> AddTabAsync(AddTabRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.AddTab(doc, request, await _language.GetBaseLanguageAsync(ct));

            var newTabId = doc.Descendants("tab").Last()
                .Attribute("id")?.Value ?? string.Empty;

            reporter?.ReportPhase("Writing", $"Adding tab '{request.Label}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);

            return new TabResult(Guid.TryParse(newTabId.Trim('{', '}'), out var g) ? g : Guid.Empty, request.Label);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to add tab to form '{request.FormName}'", ex);
        }
    }

    public async Task UpdateTabAsync(UpdateTabRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.UpdateTab(doc, request, await _language.GetBaseLanguageAsync(ct));

            reporter?.ReportPhase("Writing", $"Updating tab '{request.TabLabel}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to update tab '{request.TabLabel}' on form '{request.FormName}'", ex);
        }
    }

    public async Task RemoveTabAsync(RemoveTabRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.RemoveTab(doc, request.TabLabel, await _language.GetBaseLanguageAsync(ct));

            reporter?.ReportPhase("Writing", $"Removing tab '{request.TabLabel}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to remove tab '{request.TabLabel}' from form '{request.FormName}'", ex);
        }
    }

    public async Task<TabInfo?> FindTabAsync(FindTabRequest request, CancellationToken ct = default)
    {
        try
        {
            var (_, formXmlStr, _, _, _, _, _, _) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct);

            var doc = XDocument.Parse(formXmlStr!);
            var tabs = doc.Descendants("tab").ToList();
            var languageCode = await _language.GetBaseLanguageAsync(ct);
            var selected = FormXmlEditor.FindElement(doc, "tab", request.TabLabel, languageCode);

            for (var i = 0; i < tabs.Count; i++)
            {
                if (tabs[i] != selected)
                    continue;

                var idStr = (string?)tabs[i].Attribute("id") ?? string.Empty;
                Guid.TryParse(idStr.Trim('{', '}'), out var tabId);
                var label = FormXmlEditor.GetLabel(tabs[i], languageCode) ?? request.TabLabel;
                return new TabInfo(tabId, label, i);
            }

            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Failed to find tab '{request.TabLabel}' on form '{request.FormName}': {ex.Message}", ex);
        }
    }

    // ── Section management ────────────────────────────────────────────────

    public async Task<SectionResult> AddSectionAsync(AddSectionRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            var newSection = FormXmlEditor.AddSectionElement(doc, request, await _language.GetBaseLanguageAsync(ct));
            var sectionIdStr = (string?)newSection.Attribute("id") ?? string.Empty;
            Guid.TryParse(sectionIdStr.Trim('{', '}'), out var sectionId);

            reporter?.ReportPhase("Writing", $"Adding section '{request.Label}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);

            return new SectionResult(sectionId, request.Label, request.TabLabel);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to add section to form '{request.FormName}'", ex);
        }
    }

    public async Task UpdateSectionAsync(UpdateSectionRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.UpdateSection(doc, request, await _language.GetBaseLanguageAsync(ct));

            reporter?.ReportPhase("Writing", $"Updating section '{request.SectionLabel}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to update section '{request.SectionLabel}' on form '{request.FormName}'", ex);
        }
    }

    public async Task RemoveSectionAsync(RemoveSectionRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.RemoveSection(doc, request.SectionLabel, await _language.GetBaseLanguageAsync(ct));

            reporter?.ReportPhase("Writing", $"Removing section '{request.SectionLabel}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to remove section '{request.SectionLabel}' from form '{request.FormName}'", ex);
        }
    }

    public async Task<SectionInfo?> FindSectionAsync(FindSectionRequest request, CancellationToken ct = default)
    {
        try
        {
            var (_, formXmlStr, _, _, _, _, _, _) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct);

            var doc = XDocument.Parse(formXmlStr!);
            var languageCode = await _language.GetBaseLanguageAsync(ct);
            var selected = FormXmlEditor.FindElement(doc, "section", request.SectionLabel, languageCode);

            foreach (var tab in doc.Descendants("tab"))
            {
                var tabLabel = FormXmlEditor.GetLabel(tab, languageCode) ?? string.Empty;
                var tabIdStr = (string?)tab.Attribute("id") ?? string.Empty;
                Guid.TryParse(tabIdStr.Trim('{', '}'), out var tabId);

                foreach (var section in tab.Descendants("section"))
                {
                    if (section != selected)
                        continue;

                    var sectionLabel = FormXmlEditor.GetLabel(section, languageCode) ?? request.SectionLabel;
                    var sectionIdStr = (string?)section.Attribute("id") ?? string.Empty;
                    Guid.TryParse(sectionIdStr.Trim('{', '}'), out var sectionId);
                    return new SectionInfo(sectionId, sectionLabel, tabLabel, tabId);
                }
            }

            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Failed to find section '{request.SectionLabel}' on form '{request.FormName}': {ex.Message}", ex);
        }
    }

    // ── Field management ──────────────────────────────────────────────────

    public async Task AddFieldAsync(AddFieldRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await AddFieldsWithResultAsync(request, reporter, ct).ConfigureAwait(false);
    }

    public async Task<AddFieldsResult> AddFieldsWithResultAsync(AddFieldRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        if (request.FieldLogicalNames.Length == 0)
            throw new PpdsValidationException("FieldLogicalNames", "At least one field is required.");

        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var attributes = await _metadataService.GetAttributesAsync(entityLogicalName, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            var attrByName = attributes.ToDictionary(a => a.LogicalName, StringComparer.OrdinalIgnoreCase);

            var doc = XDocument.Parse(formXmlStr!);
            var languageCode = await _language.GetBaseLanguageAsync(ct);
            var section = FormXmlEditor.RequireSection(doc, request.SectionLabel, languageCode);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var added = new List<string>();
            var alreadyPresent = new List<string>();
            var duplicateRequests = new List<string>();
            var otherPlacements = new List<FieldPlacementNotice>();
            var nonCanonical = new List<NonCanonicalBinding>();
            var addedControls = new List<AddedFieldControl>();

            foreach (var field in request.FieldLogicalNames)
            {
                if (!attrByName.TryGetValue(field, out var attr))
                    throw new PpdsException(FormErrorCodes.ColumnNotFound,
                        $"Column '{field}' not found on entity '{entityLogicalName}'.");

                if (!seen.Add(attr.LogicalName))
                {
                    duplicateRequests.Add(field);
                    continue;
                }
                if (FormXmlEditor.FindStoredBinding(section, attr.LogicalName) is { } stored)
                {
                    alreadyPresent.Add(attr.LogicalName);
                    if (!string.Equals(stored, attr.LogicalName, StringComparison.Ordinal))
                        nonCanonical.Add(new NonCanonicalBinding(stored, attr.LogicalName));
                    continue;
                }
                var elsewhere = FormXmlEditor.FindPlacementsOutside(doc, section, attr.LogicalName, languageCode);
                if (elsewhere.Count > 0)
                    otherPlacements.Add(new FieldPlacementNotice(attr.LogicalName, elsewhere));
                var classId = ClassIdResolver.ResolveForField(attr.AttributeType);
                var controlId = FormXmlEditor.AddFieldControl(doc, request.SectionLabel, attr.LogicalName, classId,
                    string.IsNullOrWhiteSpace(attr.DisplayName) ? attr.LogicalName : attr.DisplayName, languageCode, attrByName.Keys);
                added.Add(attr.LogicalName);
                addedControls.Add(new AddedFieldControl(attr.LogicalName, controlId));
            }

            if (added.Count > 0)
            {
                reporter?.ReportPhase("Writing", $"Adding {added.Count} field(s) to section '{request.SectionLabel}'");
                ct.ThrowIfCancellationRequested();
                await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
            }
            else
            {
                ReportWarnings(FormXmlValidator.Validate(doc), reporter);
                reporter?.ReportPhase("Unchanged", $"Requested fields are already present in section '{request.SectionLabel}'.");
                ct.ThrowIfCancellationRequested();
                // Explicit solution/publication requests keep their established effects, without an XML update.
                await ApplyRequestedSideEffectsAsync(formId, entityLogicalName, request.SolutionUniqueName, request.Publish, formXmlWritten: false, ct);
            }
            return new(added.ToArray(), alreadyPresent.ToArray(), duplicateRequests.ToArray(), added.Count > 0,
                request.SolutionUniqueName is not null, request.Publish)
            {
                OtherPlacements = otherPlacements.ToArray(),
                NonCanonicalBindings = nonCanonical.ToArray(),
                AddedControls = addedControls.ToArray()
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to add fields to form '{request.FormName}'", ex);
        }
    }

    public async Task RemoveFieldAsync(RemoveFieldRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            reporter?.ReportPhase("Retrieving", $"Fetching form '{request.FormName}'");
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            var section = request.SectionLabelOrId is null ? null
                : FormXmlEditor.RequireSection(doc, request.SectionLabelOrId, await _language.GetBaseLanguageAsync(ct));
            FormXmlEditor.RemoveField(doc, request.FieldLogicalName, section);

            reporter?.ReportPhase("Writing", $"Removing field '{request.FieldLogicalName}'");
            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw Failed($"Failed to remove field '{request.FieldLogicalName}' from form '{request.FormName}'", ex);
        }
    }

    // ── Sub-grid management ───────────────────────────────────────────────

    public async Task AddSubgridAsync(AddSubgridRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        if (request.MaxRows < 2 || request.MaxRows > 250)
            throw new PpdsException(FormErrorCodes.InvalidMaxRows,
                $"--max-rows must be between 2 and 250 (got {request.MaxRows}).");

        try
        {
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            // Validate the view GUID corresponds to an existing savedqueries record.
            // Scope the pooled client to this lookup only — do not hold it across the
            // subsequent write/publish operations (Constitution D2).
            await using (var viewClient = await _pool.GetClientAsync(cancellationToken: ct))
            {
                var viewQuery = new QueryExpression("savedquery")
                {
                    ColumnSet = new ColumnSet("savedqueryid"),
                    TopCount = 1
                };
                viewQuery.Criteria.AddCondition("savedqueryid", ConditionOperator.Equal, request.DefaultViewId);
                var viewResult = await viewClient.RetrieveMultipleAsync(viewQuery, ct);
                if (viewResult.Entities.Count == 0)
                    throw new PpdsException(FormErrorCodes.ViewNotFound,
                        $"Saved query (view) with ID '{request.DefaultViewId}' not found.");
            }

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.AddSubgrid(doc, request, await _language.GetBaseLanguageAsync(ct));

            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Failed to add subgrid to form '{request.FormName}': {ex.Message}", ex);
        }
    }

    public async Task RemoveSubgridAsync(RemoveSubgridRequest request, IProgressReporter? reporter = null, CancellationToken ct = default)
    {
        await _confirmation.EnsureConfirmedAsync("forms mutation", cancellationToken: ct).ConfigureAwait(false);
        try
        {
            var (entityLogicalName, formXmlStr, formId, _, _, _, _, versions) =
                await FetchFormRecordAsync(request.EntityLogicalName, request.FormName, requireMainForm: true, ct, requireCustomizable: true);

            var doc = XDocument.Parse(formXmlStr!);
            FormXmlEditor.RemoveSubgrid(doc, request.Label, await _language.GetBaseLanguageAsync(ct));

            await WriteFormXmlAsync(doc, formId, versions, entityLogicalName, request.SolutionUniqueName, request.Publish, reporter, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (PpdsException) { throw; }
        catch (Exception ex)
        {
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Failed to remove subgrid '{request.Label}' from form '{request.FormName}': {ex.Message}", ex);
        }
    }

    // ── Internals ─────────────────────────────────────────────────────────

    private async Task<(string entityLogicalName, string? formXml, Guid formId, string resolvedName, int formType, bool isManaged, string? description, FormVersions versions)>
        FetchFormRecordAsync(string entityLogicalName, string formName, bool requireMainForm, CancellationToken ct, bool requireCustomizable = false, bool unpublished = true, bool guardWrite = true)
    {
        Entity? version = null;
        if (requireCustomizable && guardWrite)
        {
            if (!Guid.TryParse(formName, out var id))
            {
                var resolved = await FetchFormEntityAsync(entityLogicalName, formName, requireMainForm, ct, requireCustomizable);
                id = resolved.GetAttributeValue<Guid>("formid");
                formName = id.ToString();
            }
            version = await ReadFormVersionAsync(id, ct);
        }
        var form = await FetchFormEntityAsync(entityLogicalName, formName, requireMainForm, ct, requireCustomizable, unpublished).ConfigureAwait(false);
        var formType = form.GetAttributeValue<OptionSetValue>("type")?.Value ?? 0;
        return (
            entityLogicalName,
            form.GetAttributeValue<string>("formxml"),
            form.GetAttributeValue<Guid>("formid"),
            form.GetAttributeValue<string>("name") ?? formName,
            formType,
            form.GetAttributeValue<bool>("ismanaged"),
            form.GetAttributeValue<string>("description"),
            new FormVersions(version?.RowVersion, form.RowVersion)
        );
    }

    private async Task<Entity?> ReadFormVersionAsync(Guid id, CancellationToken ct)
    {
        await using var client = await _pool.GetClientAsync(cancellationToken: ct);
        return await ConditionalUpdate.ReadVersionAsync(client, "systemform", "formid", id, ct);
    }

    private async Task<Entity> FetchFormEntityAsync(
        string entityLogicalName, string formName, bool requireMainForm, CancellationToken ct,
        bool requireCustomizable = false, bool unpublished = true)
    {
        var query = new QueryExpression("systemform")
        {
            ColumnSet = new ColumnSet("formid", "name", "type", "formxml", "ismanaged", "iscustomizable", "description", "versionnumber"),
            TopCount = 2
        };
        query.Criteria.AddCondition("objecttypecode", ConditionOperator.Equal, entityLogicalName);
        if (Guid.TryParse(formName.Trim('{', '}'), out var formGuid))
            query.Criteria.AddCondition("formid", ConditionOperator.Equal, formGuid);
        else
            query.Criteria.AddCondition("name", ConditionOperator.Equal, formName);

        // systemform is a publishable entity. Read-modify-write mutations pass unpublished=true so
        // draft changes from a prior mutation (without --publish) are visible and compose instead of
        // being overwritten. Read-for-display (GetAsync) defaults to the published version unless the
        // caller opts into the draft via --unpublished.
        await using var client = await _pool.GetClientAsync(cancellationToken: ct);
        EntityCollection result;
        if (unpublished)
        {
            var unpubRequest = new RetrieveUnpublishedMultipleRequest { Query = query };
            var unpubResponse = (RetrieveUnpublishedMultipleResponse)await client.ExecuteAsync(unpubRequest, ct);
            result = unpubResponse.EntityCollection;
        }
        else
        {
            result = await client.RetrieveMultipleAsync(query, ct);
        }

        if (result.Entities.Count == 0)
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Form '{formName}' not found for entity '{entityLogicalName}'.");

        if (result.Entities.Count > 1)
            throw new PpdsException(FormErrorCodes.AmbiguousForm, $"More than one form matches '{formName}'. Use its form ID.");

        var form = result.Entities[0];
        var formType = form.GetAttributeValue<OptionSetValue>("type")?.Value ?? 0;

        if (requireMainForm && formType != MainFormType)
            throw new PpdsException(FormErrorCodes.FormNotFound,
                $"Form '{formName}' is not a Main form. Modification commands only support Main forms (type 2). Use `set-xml` to modify other form types.");

        // Dataverse silently ignores UpdateAsync on forms where iscustomizable=false — the call
        // succeeds with no error but the change does not persist. Detect this early so the user
        // gets a clear message instead of a silent no-op.
        if (requireCustomizable && form.GetAttributeValue<BooleanManagedProperty>("iscustomizable") is not { Value: true })
            throw new PpdsException(FormErrorCodes.FormNotCustomizable,
                $"Form '{formName}' on entity '{entityLogicalName}' is not customizable and cannot be modified by PPDS. " +
                "Ask the solution owner to allow customization in the source solution's managed properties and deploy that change before retrying.");

        return form;
    }

    private async Task WriteFormXmlAsync(
        XDocument doc,
        Guid formId,
        FormVersions versions,
        string entityLogicalName,
        string? solutionUniqueName,
        bool publish,
        IProgressReporter? reporter,
        CancellationToken ct)
    {
        var xml = doc.ToString(SaveOptions.DisableFormatting);
        ReportWarnings(FormXmlValidator.Validate(XDocument.Parse(xml)), reporter);

        await SubmitFormXmlAsync(xml, formId, versions, ct);

        await ApplyRequestedSideEffectsAsync(formId, entityLogicalName, solutionUniqueName, publish, formXmlWritten: true, ct);
    }

    private static void ReportWarnings(IReadOnlyList<string> warnings, IProgressReporter? reporter)
    {
        foreach (var warning in warnings)
            reporter?.ReportWarning(warning);
    }

    /// <summary>
    /// Runs the explicit solution association, then the explicit publication, after the form XML step of the CLI form
    /// writers. Sends exactly what <see cref="ApplySideEffectsAsync"/> sends, in the same order. A failure of either step
    /// other than a cancellation or a <see cref="PpdsException"/> is <see cref="FormErrorCodes.SolutionAssociationFailed"/>
    /// or <see cref="FormErrorCodes.PublicationFailed"/>, and its message says whether the form XML was written, whether
    /// the association completed and, for an association failure, that publication was not attempted.
    /// </summary>
    private async Task ApplyRequestedSideEffectsAsync(
        Guid formId,
        string entityLogicalName,
        string? solutionUniqueName,
        bool publish,
        bool formXmlWritten,
        CancellationToken ct)
    {
        var state = formXmlWritten
            ? "The form XML was written"
            : "The form XML needed no change and was not written";
        if (solutionUniqueName is not null)
        {
            try
            {
                await ApplySideEffectsAsync(formId, entityLogicalName, solutionUniqueName, false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
            {
                throw new PpdsException(FormErrorCodes.SolutionAssociationFailed,
                    $"{state}; adding the form to solution '{solutionUniqueName}' then failed: {ex.Message}" +
                    (publish ? " Publication was not attempted." : ""), ex);
            }
            state += $" and the form was added to solution '{solutionUniqueName}'";
        }

        if (publish)
        {
            try
            {
                await ApplySideEffectsAsync(formId, entityLogicalName, null, true, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not PpdsException)
            {
                throw new PpdsException(FormErrorCodes.PublicationFailed,
                    $"{state}; publishing table '{entityLogicalName}' then failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// What stopped a form command, with the code of that failure. <see cref="FormErrorCodes.InvalidFormXml"/> is only for
    /// form XML that cannot be read, not for a lost connection or a refusal by Dataverse (#1672).
    /// </summary>
    private static PpdsException Failed(string what, Exception ex)
        => new(ex is System.Xml.XmlException ? FormErrorCodes.InvalidFormXml : ExceptionMapper.Map(ex).Code, $"{what}: {ex.Message}", ex);

    private readonly record struct FormVersions(string? Published, string? Draft);

    // On systemform, draft saves advance only the unpublished version. Recheck it just before saving.
    // Dataverse compares the normal row version and rejects an intervening publish. A draft save
    // after the last read can still race the update.
    private async Task SubmitFormXmlAsync(string xml, Guid formId, FormVersions versions, CancellationToken ct, string? repairName = null)
    {
        var published = await ReadFormVersionAsync(formId, ct);
        var query = new QueryExpression("systemform") { ColumnSet = new ColumnSet("versionnumber"), TopCount = 1 };
        query.Criteria.AddCondition("formid", ConditionOperator.Equal, formId);

        string? draftVersion;
        await using (var reader = await _pool.GetClientAsync(cancellationToken: ct))
        {
            var response = (RetrieveUnpublishedMultipleResponse)await reader.ExecuteAsync(new RetrieveUnpublishedMultipleRequest { Query = query }, ct);
            draftVersion = response.EntityCollection.Entities.SingleOrDefault()?.RowVersion;
        }

        var rowVersion = CheckedFormWriteVersion(versions.Draft, draftVersion, published);
        if (versions.Published != published?.RowVersion)
            throw StaleFormDraft();

        try
        {
            await using var client = await _pool.GetClientAsync(cancellationToken: ct);
            var update = new Entity("systemform", formId) { ["formxml"] = xml };
            await ConditionalUpdate.SendAsync(client, update, rowVersion, "form", FormErrorCodes.StaleDraft, ct);
        }
        catch (Exception ex) when (repairName is not null && ex is not PpdsException { ErrorCode: FormErrorCodes.StaleDraft })
        {
            throw RepairSubmissionFailure(ex, repairName, ct);
        }
    }

    private static string CheckedFormWriteVersion(string? expectedDraft, string? currentDraft, Entity? published)
    {
        var writeVersion = published is null ? currentDraft : published.RowVersion;
        if (string.IsNullOrWhiteSpace(expectedDraft) || string.IsNullOrWhiteSpace(currentDraft) || string.IsNullOrWhiteSpace(writeVersion))
            throw new PpdsException(FormErrorCodes.StaleDraft, "The form was read without a row version. Nothing was written. Run the command again.");
        if (expectedDraft != currentDraft)
            throw StaleFormDraft();
        return writeVersion;
    }

    private static PpdsException StaleFormDraft() => new(FormErrorCodes.StaleDraft,
        "The form was changed by someone else since it was read. Nothing was written. Run the command again.");

    private async Task ApplySideEffectsAsync(
        Guid formId,
        string entityLogicalName,
        string? solutionUniqueName,
        bool publish,
        CancellationToken ct)
    {
        if (solutionUniqueName is not null)
        {
            var request = new AddSolutionComponentRequest
            {
                ComponentId = formId,
                ComponentType = SystemFormComponentType,
                SolutionUniqueName = solutionUniqueName,
                AddRequiredComponents = false
            };

            try
            {
                // D2: acquire, use, release — own client per operation
                await using var solutionClient = await _pool.GetClientAsync(cancellationToken: ct);
                await solutionClient.ExecuteAsync(request, ct);
            }
            catch (FaultException<OrganizationServiceFault> ex) when (ex.Detail?.ErrorCode == -2147159998)
            {
                // Component already in solution — treat as no-op (mirrors PluginRegistrationService.AddToSolutionAsync)
                _logger.LogDebug(
                    "Form {FormId} already exists in solution {SolutionName}, skipping",
                    formId, solutionUniqueName);
            }
        }

        if (publish)
        {
            // D2: acquire, use, release — own client per operation
            await using var publishClient = await _pool.GetClientAsync(cancellationToken: ct);
            var entityXml = $"<entity>{System.Security.SecurityElement.Escape(entityLogicalName)}</entity>";
            var parameterXml = $"<importexportxml><entities>{entityXml}</entities></importexportxml>";
            var environmentKey = publishClient.ConnectedOrgUniqueName ?? "default";
            await publishClient.PublishXmlAsync(parameterXml, environmentKey, ct);
        }
    }

    private static IReadOnlyList<TabDetail> ParseTabs(XDocument doc, int languageCode)
    {
        var result = new List<TabDetail>();
        foreach (var tab in doc.Descendants("tab"))
        {
            var idStr = (string?)tab.Attribute("id") ?? string.Empty;
            Guid.TryParse(idStr.Trim('{', '}'), out var tabId);
            var name = (string?)tab.Attribute("name") ?? string.Empty;
            var label = FormXmlEditor.GetLabel(tab, languageCode) ?? string.Empty;
            var expanded = (string?)tab.Attribute("expanded") == "1";
            var visible = (string?)tab.Attribute("visible") != "0";
            var columnCount = tab.Element("columns")?.Elements("column").Count() ?? 1;

            result.Add(new TabDetail(tabId, name, label, expanded, visible, columnCount, ParseSections(tab, languageCode)));
        }

        return result;
    }

    private static IReadOnlyList<SectionDetail> ParseSections(XElement tab, int languageCode)
    {
        var result = new List<SectionDetail>();
        foreach (var section in tab.Descendants("section"))
        {
            var idStr = (string?)section.Attribute("id") ?? string.Empty;
            Guid.TryParse(idStr.Trim('{', '}'), out var sectionId);
            var sectionName = (string?)section.Attribute("name") ?? string.Empty;
            var label = FormXmlEditor.GetLabel(section, languageCode) ?? string.Empty;
            var columns = ParseSectionColumns((string?)section.Attribute("columns"));

            var fields = new List<FieldDetail>();
            var subgrids = new List<SubgridDetail>();
            var rowNum = 0;
            var colNum = 0;

            foreach (var cell in section.Descendants("cell"))
            {
                var control = cell.Element("control");
                if (control is null) continue;

                var classId = (string?)control.Attribute("classid");
                if (string.Equals(classId, ClassIdResolver.SubgridClassId, StringComparison.OrdinalIgnoreCase))
                {
                    var sgName = (string?)control.Attribute("id") ?? string.Empty;
                    var sgLabel = FormXmlEditor.GetLabel(cell, languageCode) ?? string.Empty;
                    var targetEntity = (string?)control.Element("parameters")?.Element("TargetEntityType") ?? string.Empty;
                    var viewIdStr = (string?)control.Element("parameters")?.Element("ViewId") ?? string.Empty;
                    Guid.TryParse(viewIdStr.Trim('{', '}'), out var viewId);
                    var relationship = (string?)control.Element("parameters")?.Element("RelationshipName");
                    subgrids.Add(new SubgridDetail(sgName, sgLabel, targetEntity, viewId, relationship));
                }
                else
                {
                    var fieldName = (string?)control.Attribute("datafieldname") ?? string.Empty;
                    var fieldLabel = FormXmlEditor.GetLabel(cell, languageCode);
                    fields.Add(new FieldDetail(fieldName, fieldLabel, colNum, rowNum));
                    colNum++;
                    if (colNum >= columns) { colNum = 0; rowNum++; }
                }
            }

            result.Add(new SectionDetail(sectionId, sectionName, label, columns, fields, subgrids));
        }

        return result;
    }

    // Dataverse stores one "1" per column ("11" is two columns); a plain number such as "2" also occurs.
    private static int ParseSectionColumns(string? value)
        => !string.IsNullOrEmpty(value) && value.All(c => c == '1') ? value.Length
            : int.TryParse(value, out var columns) ? columns : 1;

    private static string FormTypeName(int typeCode) => typeCode switch
    {
        1 => "Dashboard",
        2 => "Main",
        3 => "Mobile - Express",
        4 => "Preview",
        5 => "Mobile - Task",
        6 => "Quick View",
        7 => "Quick Create",
        8 => "Dialog",
        10 => "Power BI Dashboard",
        11 => "Card",
        12 => "Main - Interactive experience",
        100 => "Other",
        _ => $"Type {typeCode}"
    };
}
