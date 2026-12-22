using System;
using System.Collections.Generic;

namespace PPDS.Dataverse.Metadata.Authoring;

/// <summary>
/// Result of a create relationship operation.
/// </summary>
public sealed class CreateRelationshipResult
{
    /// <summary>Gets or sets the schema name of the created relationship.</summary>
    public string SchemaName { get; set; } = "";

    /// <summary>Gets or sets the metadata identifier of the created relationship.</summary>
    public Guid MetadataId { get; set; }

    /// <summary>Gets or sets whether the operation was a dry run.</summary>
    public bool WasDryRun { get; set; }

    /// <summary>
    /// Gets or sets the six cascade settings as Dataverse stored them or, in a dry run, as they would be sent. Null for
    /// a many-to-many relationship, which has none.
    /// </summary>
    public IReadOnlyList<CascadeSettingValue>? CascadeSettings { get; set; }

    /// <summary>Gets or sets the validation messages produced during the operation.</summary>
    public ValidationMessage[] ValidationMessages { get; set; } = [];
}

/// <summary>One cascade setting of a created relationship.</summary>
/// <param name="Setting">The setting: Assign, Delete, Merge, Reparent, Share or Unshare.</param>
/// <param name="After">The value stored or, in a dry run, the value that would be sent.</param>
/// <param name="Requested">Whether the caller gave this setting.</param>
public sealed record CascadeSettingValue(string Setting, string After, bool Requested);
