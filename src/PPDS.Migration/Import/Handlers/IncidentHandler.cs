using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;

namespace PPDS.Migration.Import.Handlers
{
    /// <summary>
    /// Handles state transitions for incident (case) records.
    /// Resolved cases use CloseIncident; canceled cases use SetStateRequest (null SdkMessage).
    /// </summary>
    internal class IncidentHandler : IRecordTransformer, IStateTransitionHandler
    {
        /// <inheritdoc />
        public bool CanHandle(string entityLogicalName)
            => entityLogicalName.Equals("incident", StringComparison.OrdinalIgnoreCase);

        /// <inheritdoc />
        public Entity Transform(Entity record, ImportContext context)
        {
            // statecode/statuscode already stripped by TieredImporter before Transform is called
            return record;
        }

        /// <inheritdoc />
        public StateTransitionData? GetTransition(Entity record, ImportContext context)
        {
            var stateCode = record.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0;
            var statusCode = record.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1;

            if (stateCode == 0) return null; // Active

            // CloseIncident is documented for closing a case with a resolution, which a canceled case does not have.
            if (stateCode != 1)
            {
                return new StateTransitionData
                {
                    EntityName = "incident",
                    RecordId = record.Id,
                    StateCode = stateCode,
                    StatusCode = statusCode
                };
            }

            return new StateTransitionData
            {
                EntityName = "incident",
                RecordId = record.Id,
                StateCode = stateCode,
                StatusCode = statusCode,
                SdkMessage = "CloseIncident",
                MessageData = new Dictionary<string, object>
                {
                    ["IncidentResolution"] = new Entity("incidentresolution")
                    {
                        ["incidentid"] = new EntityReference("incident", record.Id),
                        ["subject"] = "Resolved (migrated)"
                    },
                    ["Status"] = new OptionSetValue(statusCode)
                }
            };
        }
    }
}
