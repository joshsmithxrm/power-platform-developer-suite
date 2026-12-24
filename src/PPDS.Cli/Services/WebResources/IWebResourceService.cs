using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PPDS.Dataverse.Models;

namespace PPDS.Cli.Services.WebResources;

/// <summary>
/// Service for querying, updating, and publishing Dataverse web resources.
/// </summary>
public interface IWebResourceService
{
    /// <summary>
    /// Lists web resources, optionally filtered by solution and/or type.
    /// </summary>
    /// <param name="solutionId">Optional solution ID filter. Uses ConditionOperator.In with component IDs.</param>
    /// <param name="textOnly">If true, excludes binary types (PNG/JPG/GIF/XAP/ICO).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<ListResult<WebResourceInfo>> ListAsync(
        Guid? solutionId = null,
        bool textOnly = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a web resource by ID (metadata only, no content).
    /// </summary>
    /// <param name="id">The web resource ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<WebResourceInfo?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a web resource by exact name (metadata only, no content).
    /// </summary>
    /// <param name="name">The web resource logical name (exact match).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<WebResourceInfo?> GetByNameAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new web resource. Does NOT publish.
    /// </summary>
    /// <param name="request">The creation request (name, type, content, optional solution binding).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created ID and non-blocking publisher-prefix warnings.</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>WebResource.AlreadyExists</c> when a resource with the same name exists.
    /// </exception>
    Task<CreateWebResourceResult> CreateAsync(CreateWebResourceRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the content of a web resource, optionally unpublished.
    /// </summary>
    /// <param name="id">The web resource ID.</param>
    /// <param name="published">If true, gets published content (standard query). If false, uses RetrieveUnpublished.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Null only when the resource does not exist: a published query with zero rows, or a missing-record
    /// (ObjectDoesNotExist) fault on the draft (RetrieveUnpublished) request. Otherwise the resource with its decoded
    /// content; valid empty text (including empty base64) is <c>""</c>. <see cref="WebResourceContent.Content"/> is
    /// null only for a known binary type (<see cref="WebResourceInfo.IsBinaryType"/>) whose reply carried no content;
    /// its metadata is kept. A missing-record fault on the published query, a null published reply, a null, wrongly
    /// typed or entity-less draft reply, a row for another record, and a reply without content for any other type
    /// raise <c>External.ServiceUnavailable</c> (#2084). Callers that
    /// accept other implementations must still treat a non-null result with null content for a non-binary type as
    /// a failed read, never as absence or as empty text.
    /// </returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown when the read fails with a Dataverse or connection failure, with <c>Connection.Throttled</c>,
    /// <c>Connection.Timeout</c>, <c>Connection.Failed</c>, <c>Auth.Expired</c>, <c>Auth.InsufficientPermissions</c>
    /// or <c>External.ServiceUnavailable</c> (#2010), and with <c>WebResource.NotEditable</c> when the content of a
    /// non-binary type is not valid UTF-8 (#2534). A cancellation the caller requested is not wrapped, and an
    /// exception that is neither a Dataverse nor a connection failure (for example malformed base64 content)
    /// propagates unchanged.
    /// </exception>
    Task<WebResourceContent?> GetContentAsync(
        Guid id,
        bool published = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the modified time and row version together for conflict detection.
    /// </summary>
    /// <param name="id">The web resource ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The modified time and row version; null only when the query returns zero rows (the resource does not exist).</returns>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown when the read fails, with the same codes as <see cref="GetContentAsync"/> (#2010). A null reply, a row
    /// for another record or table, and a row without a modified time raise <c>External.ServiceUnavailable</c>, so a
    /// conflict check never takes them for a deleted or changed resource and writes nothing (#2084). A cancellation
    /// the caller requested is not wrapped.
    /// </exception>
    Task<WebResourceVersion?> GetModifiedOnAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the content of a web resource. Does NOT publish.
    /// </summary>
    /// <param name="id">The web resource ID.</param>
    /// <param name="content">The text content (will be base64 encoded before sending).</param>
    /// <param name="expectedRowVersion">When supplied, update only if this version still matches.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>WebResource.NotFound</c> when the resource does not exist, <c>WebResource.NotEditable</c>
    /// when it is a binary type, and <c>WebResource.Conflict</c>, with nothing written, when the resource no longer has
    /// <paramref name="expectedRowVersion"/> or that version is blank.
    /// </exception>
    Task UpdateContentAsync(Guid id, string content, CancellationToken cancellationToken = default, string? expectedRowVersion = null);

    /// <summary>
    /// Updates the content of a web resource from a raw byte payload. Unlike the text overload,
    /// binary types (PNG/JPG/GIF/ICO/XAP) are allowed — the payload replaces the stored content
    /// verbatim. Does NOT publish.
    /// </summary>
    /// <param name="id">The web resource ID.</param>
    /// <param name="content">The raw content bytes (will be base64 encoded before sending).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="expectedRowVersion">When supplied, update only if this version still matches.</param>
    /// <exception cref="PPDS.Cli.Infrastructure.Errors.PpdsException">
    /// Thrown with <c>WebResource.Conflict</c>, and nothing written, when the resource no longer has
    /// <paramref name="expectedRowVersion"/> or that version is blank.
    /// </exception>
    Task UpdateContentAsync(Guid id, byte[] content, CancellationToken cancellationToken = default, string? expectedRowVersion = null);

    /// <summary>
    /// Publishes specific web resources via PublishXml.
    /// </summary>
    /// <param name="ids">The web resource IDs to publish.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of web resources published.</returns>
    Task<int> PublishAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes all customizations via PublishAllXml.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task PublishAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Web resource metadata (no content). <c>RowVersion</c> is the concurrency token of the same read; only the reads of one
/// resource fill it, a list does not.
/// </summary>
public record WebResourceInfo(
    Guid Id,
    string Name,
    string? DisplayName,
    int WebResourceType,
    bool IsManaged,
    string? CreatedByName,
    DateTime? CreatedOn,
    string? ModifiedByName,
    DateTime? ModifiedOn,
    string? RowVersion = null)
{
    /// <summary>
    /// Human-readable type name derived from type code.
    /// Single code path for all surfaces (Constitution A2).
    /// </summary>
    public string TypeName => GetTypeName(WebResourceType);

    /// <summary>
    /// Maps a webresourcetype code to its human-readable name.
    /// </summary>
    public static string GetTypeName(int webResourceType) => webResourceType switch
    {
        1 => "HTML",
        2 => "CSS",
        3 => "JavaScript",
        4 => "XML",
        5 => "PNG",
        6 => "JPG",
        7 => "GIF",
        8 => "XAP (Silverlight)",
        9 => "XSL",
        10 => "ICO",
        11 => "SVG",
        12 => "RESX",
        _ => $"Unknown ({webResourceType})"
    };

    /// <summary>
    /// File extension derived from type code (without dot).
    /// </summary>
    public string FileExtension => WebResourceType switch
    {
        1 => "html",
        2 => "css",
        3 => "js",
        4 => "xml",
        5 => "png",
        6 => "jpg",
        7 => "gif",
        8 => "xap",
        9 => "xsl",
        10 => "ico",
        11 => "svg",
        12 => "resx",
        _ => "bin"
    };

    /// <summary>
    /// Whether this type is text-based and editable in an editor.
    /// </summary>
    public bool IsTextType => WebResourceType is 1 or 2 or 3 or 4 or 9 or 11 or 12;

    /// <summary>
    /// Whether a type code is one of the known binary types (PNG, JPG, GIF, XAP, ICO). Only these may come back from
    /// a content read without content (#2084); an unknown code is not assumed to be binary.
    /// </summary>
    public static bool IsBinaryType(int webResourceType) => webResourceType is 5 or 6 or 7 or 8 or 10;
}

/// <summary>
/// Web resource content with metadata needed for editing.
/// </summary>
public record WebResourceContent(
    Guid Id,
    string Name,
    int WebResourceType,
    string? Content,
    DateTime? ModifiedOn);

/// <summary>
/// Request to create a new web resource from raw content.
/// </summary>
/// <param name="Name">Logical name of the new web resource (e.g., <c>new_/icons/vet.svg</c>).</param>
/// <param name="DisplayName">Display name; defaults to <paramref name="Name"/> when null.</param>
/// <param name="WebResourceType">Dataverse webresourcetype code (1–12).</param>
/// <param name="Content">Raw content bytes (base64 encoded before sending).</param>
/// <param name="SolutionUniqueName">Optional solution to add the resource to (atomic, via CreateRequest's SolutionUniqueName parameter).</param>
public sealed record CreateWebResourceRequest(
    string Name,
    string? DisplayName,
    int WebResourceType,
    byte[] Content,
    string? SolutionUniqueName);

/// <summary>Created resource and non-blocking naming diagnostics for every surface.</summary>
public sealed record CreateWebResourceResult(Guid Id, IReadOnlyList<WebResourceWarning> Warnings);

/// <summary>A structured, non-blocking web-resource diagnostic.</summary>
public sealed record WebResourceWarning(string Code, string Message);

/// <summary>The modified time and concurrency token returned by the same read.</summary>
public sealed record WebResourceVersion(DateTime ModifiedOn, string? RowVersion);
