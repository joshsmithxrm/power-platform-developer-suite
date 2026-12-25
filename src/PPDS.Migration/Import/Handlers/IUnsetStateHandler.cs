using Microsoft.Xrm.Sdk;

namespace PPDS.Migration.Import.Handlers
{
    /// <summary>
    /// A state handler that knows states of its table which the import does not set, so that the import can say so.
    /// </summary>
    internal interface IUnsetStateHandler
    {
        /// <summary>The names of these states, for a message.</summary>
        string UnsetStates { get; }

        /// <summary>
        /// Whether <see cref="IStateTransitionHandler.GetTransition"/> plans nothing for the record although a new record
        /// is not created in the state the file has.
        /// </summary>
        bool IsStateNotSet(Entity record);
    }
}
