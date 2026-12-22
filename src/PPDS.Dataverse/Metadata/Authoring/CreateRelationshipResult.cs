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
    /// Gets or sets the six cascade settings sent (or, in a dry run, that would be sent), by action name: the values
    /// given, and the default for each one not given. Empty for a many-to-many relationship, which has none.
    /// </summary>
    public IReadOnlyDictionary<string, string> CascadeSettings { get; set; } = new Dictionary<string, string>();

    /// <summary>Gets or sets the validation messages produced during the operation.</summary>
    public ValidationMessage[] ValidationMessages { get; set; } = [];
}
