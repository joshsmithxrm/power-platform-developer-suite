using System;

namespace PPDS.Migration.Models
{
    /// <summary>
    /// An entity that a schema was asked for and that is not in it.
    /// </summary>
    public class EntityNotRead
    {
        /// <summary>
        /// Gets or sets the name that was asked for.
        /// </summary>
        public string LogicalName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets whether no entity has this name. When false, the user may not read the entity.
        /// </summary>
        public bool DoesNotExist { get; set; }

        /// <summary>
        /// Gets or sets the refusal that Dataverse answered with.
        /// </summary>
        public Exception? Error { get; set; }
    }
}
