using System;
using System.Collections.Generic;

namespace PPDS.Migration.Models
{
    /// <summary>
    /// Collection of user mappings for migrating user references between environments.
    /// </summary>
    /// <remarks>
    /// <para>Lookup order when resolving a user reference:</para>
    /// <list type="number">
    ///   <item>Explicit mapping in <see cref="Mappings"/> dictionary</item>
    ///   <item><see cref="DefaultUserId"/> if set</item>
    ///   <item>Left out of the write, when <see cref="UseCurrentUserAsDefault"/> is true</item>
    ///   <item>Original user ID unchanged if none applies</item>
    /// </list>
    /// <para>Note: <see cref="UseCurrentUserAsDefault"/> is checked by the import logic,
    /// not by <see cref="TryGetMappedUserId"/>. It never changes a user on a record that already exists.</para>
    /// <para>The importer applies the mapping, <see cref="DefaultUserId"/> and this setting
    /// to <c>systemuser</c> references only. A <c>team</c> reference never goes through it.</para>
    /// </remarks>
    public class UserMappingCollection
    {
        /// <summary>
        /// Gets or sets the user mappings.
        /// Key is source user ID, value is the mapping.
        /// </summary>
        public Dictionary<Guid, UserMapping> Mappings { get; set; } = new();

        // Only a source-specific decision can resolve a conflict. True acknowledges
        // the importer, false requires an explicit target if this source is used.
        internal Dictionary<Guid, bool> IdentityConflicts { get; private set; } = new();

        // Preserve guarded decisions across default System.Text.Json round trips.
        // Keep the existing JSON shape for collections without conflicts.
        [System.Text.Json.Serialization.JsonInclude]
        [System.Text.Json.Serialization.JsonPropertyName("IdentityConflicts")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        internal Dictionary<Guid, bool>? SerializedIdentityConflicts
        {
            get => IdentityConflicts.Count == 0 ? null : IdentityConflicts;
            init => IdentityConflicts = value ?? throw new System.Text.Json.JsonException("Invalid identity conflict data.");
        }

        /// <summary>
        /// Gets or sets the default user ID to use when no mapping is found.
        /// If null, unmapped users are left as-is (unless <see cref="UseCurrentUserAsDefault"/> is true).
        /// </summary>
        public Guid? DefaultUserId { get; set; }

        /// <summary>
        /// Gets or sets whether a user without a mapping is left out of the write, so that the importing user owns new records.
        /// Checked by import logic after <see cref="DefaultUserId"/>: it applies only when the user has no
        /// entry in <see cref="Mappings"/> and <see cref="DefaultUserId"/> is not set.
        /// </summary>
        /// <remarks>
        /// <para>An owner is left out of the write: Dataverse gives a new record to the user that writes it, and a
        /// record that already exists keeps its owner.</para>
        /// <para>Any other user column is left out too, if <see cref="Import.ImportOptions.CurrentUserId"/> is set: a
        /// record that already exists keeps its value, and in a new record the column is empty unless Dataverse fills it.
        /// A new record fails if Dataverse needs the value. A user that the same import wrote is sent. Without that ID the source user is sent.</para>
        /// <para>The import reports both with the warning <see cref="Progress.ImportWarningCodes.UserMappingFallback"/>.</para>
        /// </remarks>
        public bool UseCurrentUserAsDefault { get; set; } = true;

        // An identity conflict needs its own decision, so it never falls back.
        internal bool FallsBackToImporter(Guid sourceUserId) =>
            UseCurrentUserAsDefault && !IdentityConflicts.ContainsKey(sourceUserId) && !TryGetMappedUserId(sourceUserId, out _);

        /// <summary>
        /// Tries to get the mapped user ID for a source user.
        /// Checks <see cref="Mappings"/> first, then <see cref="DefaultUserId"/> for sources without an identity conflict.
        /// </summary>
        /// <param name="sourceUserId">The source user ID.</param>
        /// <param name="targetUserId">The mapped target user ID, or <see cref="Guid.Empty"/> if not found.</param>
        /// <returns>True if a mapping was found or <see cref="DefaultUserId"/> applies; false otherwise.</returns>
        public bool TryGetMappedUserId(Guid sourceUserId, out Guid targetUserId)
        {
            if (Mappings.TryGetValue(sourceUserId, out var mapping))
            {
                targetUserId = mapping.TargetUserId;
                return true;
            }

            if (!IdentityConflicts.ContainsKey(sourceUserId) && DefaultUserId.HasValue)
            {
                targetUserId = DefaultUserId.Value;
                return true;
            }

            targetUserId = Guid.Empty;
            return false;
        }
    }

    /// <summary>
    /// Represents a mapping from a source user to a target user.
    /// </summary>
    public class UserMapping
    {
        /// <summary>
        /// Gets or sets the source user ID.
        /// </summary>
        public Guid SourceUserId { get; set; }

        /// <summary>
        /// Gets or sets the source user name (for reference/display).
        /// </summary>
        public string? SourceUserName { get; set; }

        /// <summary>
        /// Gets or sets the target user ID.
        /// </summary>
        public Guid TargetUserId { get; set; }

        /// <summary>
        /// Gets or sets the target user name (for reference/display).
        /// </summary>
        public string? TargetUserName { get; set; }
    }
}
