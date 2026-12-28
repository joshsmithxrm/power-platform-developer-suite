namespace PPDS.Migration.Import
{
    /// <summary>
    /// Represents the create/update validity of a field in the target environment.
    /// </summary>
    /// <param name="IsValidForCreate">Whether the field can be set during create operations.</param>
    /// <param name="IsValidForUpdate">Whether the field can be set during update operations.</param>
    public readonly record struct FieldValidity(bool IsValidForCreate, bool IsValidForUpdate)
    {
        // Dataverse enforces only this level on SDK writes. A business-required column can be left empty.
        internal bool IsSystemRequired { get; init; }

        // Dataverse fills the column in a new record that is sent without it (a choice or yes/no column with a default).
        internal bool HasCreateDefault { get; init; }

        // Column security: a write that names the column needs a permission of its own.
        internal bool IsSecured { get; init; }
    }
}
