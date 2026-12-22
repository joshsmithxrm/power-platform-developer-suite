namespace PPDS.Dataverse.Metadata.Authoring;

/// <summary>
/// Machine-readable error codes for metadata authoring validation failures.
/// </summary>
public static class MetadataErrorCodes
{
    /// <summary>Schema name is invalid (must start with letter, alphanumeric + underscore only).</summary>
    public const string InvalidSchemaName = "INVALID_SCHEMA_NAME";

    /// <summary>Schema name does not start with the expected publisher prefix.</summary>
    public const string InvalidPrefix = "INVALID_PREFIX";

    /// <summary>A required field is missing or empty.</summary>
    public const string MissingRequiredField = "MISSING_REQUIRED_FIELD";

    /// <summary>A numeric or length constraint is invalid (e.g., MaxLength &lt; 1).</summary>
    public const string InvalidConstraint = "INVALID_CONSTRAINT";

    /// <summary>Key attribute count is outside the allowed range (1-16).</summary>
    public const string InvalidKeyAttributeCount = "INVALID_KEY_ATTRIBUTE_COUNT";

    /// <summary>Duplicate option values detected within a single option set.</summary>
    public const string DuplicateOptionValue = "DUPLICATE_OPTION_VALUE";

    /// <summary>The referenced entity was not found.</summary>
    public const string EntityNotFound = "ENTITY_NOT_FOUND";

    /// <summary>Lookup columns must be created via a relationship, not directly.</summary>
    public const string UseRelationshipForLookup = "USE_RELATIONSHIP_FOR_LOOKUP";

    /// <summary>The maximum number of alternate keys per entity has been reached.</summary>
    public const string KeyLimitExceeded = "KEY_LIMIT_EXCEEDED";

    /// <summary>One or more key attributes are invalid for alternate key use.</summary>
    public const string InvalidKeyAttribute = "INVALID_KEY_ATTRIBUTE";

    /// <summary>A component with the same schema name already exists.</summary>
    public const string DuplicateSchemaName = "DUPLICATE_SCHEMA_NAME";

    /// <summary>Cannot delete a managed component.</summary>
    public const string CannotDeleteManaged = "CANNOT_DELETE_MANAGED";

    /// <summary>Deletion is blocked by existing dependencies.</summary>
    public const string DependencyConflict = "DEPENDENCY_CONFLICT";

    /// <summary>The targeted status reason or local option was not found by value or label.</summary>
    public const string OptionNotFound = "OPTION_NOT_FOUND";

    /// <summary>
    /// A Dataverse SDK request failed with an unexpected error. This makes no statement about whether a write was
    /// applied: for a write that was sent and not answered the message says the outcome is unknown and how to check it.
    /// </summary>
    public const string SdkOperationFailed = "SDK_OPERATION_FAILED";

    /// <summary>
    /// The write request returned success, but a follow-up confirmation (for example the stored option colour) failed
    /// or disagreed. The message states what was written and that publication was not attempted when it was requested.
    /// </summary>
    public const string WriteNotConfirmed = "WRITE_NOT_CONFIRMED";

    /// <summary>
    /// The write was committed (and its labels confirmed, when labels were sent), but the publication requested with it
    /// was cancelled: whether it was published is unknown when the publish request had been sent, and it is not published
    /// when the cancellation came first. The message states what was written, which of the two applies, and the publish
    /// command that completes it.
    /// </summary>
    public const string PublishNotCompleted = "PUBLISH_NOT_COMPLETED";
}
