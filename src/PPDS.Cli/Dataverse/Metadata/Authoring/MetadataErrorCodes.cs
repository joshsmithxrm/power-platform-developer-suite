namespace PPDS.Dataverse.Metadata.Authoring;

/// <summary>
/// Machine-readable error codes for metadata authoring validation failures.
/// </summary>
public static class MetadataErrorCodes
{
    /// <summary>Schema name is invalid (must start with letter, alphanumeric + underscore only).</summary>
    public const string InvalidSchemaName = "MetadataAuthoring.InvalidSchemaName";

    /// <summary>Schema name does not start with the expected publisher prefix.</summary>
    public const string InvalidPrefix = "MetadataAuthoring.InvalidPrefix";

    /// <summary>A required field is missing or empty.</summary>
    public const string MissingRequiredField = "Validation.RequiredField";

    /// <summary>A numeric or length constraint is invalid (e.g., MaxLength &lt; 1).</summary>
    public const string InvalidConstraint = "Validation.InvalidValue";

    /// <summary>Key attribute count is outside the allowed range (1-16).</summary>
    public const string InvalidKeyAttributeCount = "MetadataAuthoring.InvalidKeyAttributeCount";

    /// <summary>Duplicate option values detected within a single option set.</summary>
    public const string DuplicateOptionValue = "MetadataAuthoring.DuplicateOptionValue";

    /// <summary>The referenced entity was not found.</summary>
    public const string EntityNotFound = "MetadataAuthoring.EntityNotFound";

    /// <summary>Lookup columns must be created via a relationship, not directly.</summary>
    public const string UseRelationshipForLookup = "MetadataAuthoring.UseRelationshipForLookup";

    /// <summary>The maximum number of alternate keys per entity has been reached.</summary>
    public const string KeyLimitExceeded = "MetadataAuthoring.KeyLimitExceeded";

    /// <summary>One or more key attributes are invalid for alternate key use.</summary>
    public const string InvalidKeyAttribute = "MetadataAuthoring.InvalidKeyAttribute";

    /// <summary>A component with the same schema name already exists.</summary>
    public const string DuplicateSchemaName = "MetadataAuthoring.DuplicateSchemaName";

    /// <summary>Cannot delete a managed component.</summary>
    public const string CannotDeleteManaged = "MetadataAuthoring.CannotDeleteManaged";

    /// <summary>Deletion is blocked by existing dependencies.</summary>
    public const string DependencyConflict = "MetadataAuthoring.DependencyConflict";

    /// <summary>The targeted status reason or local option was not found by value or label.</summary>
    public const string OptionNotFound = "MetadataAuthoring.OptionNotFound";

    /// <summary>
    /// A Dataverse SDK request failed with an unexpected error. A write that was sent and not answered is
    /// <see cref="WriteNotConfirmed"/>.
    /// </summary>
    public const string SdkOperationFailed = "MetadataAuthoring.SdkOperationFailed";

    /// <summary>
    /// The write was sent, and what Dataverse stored is not known or not what was asked: there was no answer, or a
    /// follow-up confirmation (for example the stored option colour) failed or disagreed. The message states what was
    /// sent or written, what to check, and that publication was not attempted when it was requested.
    /// </summary>
    public const string WriteNotConfirmed = "MetadataAuthoring.WriteNotConfirmed";

    /// <summary>
    /// The write was committed (and its labels confirmed, when labels were sent), but the publication requested with it
    /// was cancelled or not answered: whether it was published is unknown when the publish request had been sent, and it is
    /// not published when a cancellation came first. The message states what was written, which of the two applies, and the publish
    /// command that completes it.
    /// </summary>
    public const string PublishNotCompleted = "MetadataAuthoring.PublishNotCompleted";
}
