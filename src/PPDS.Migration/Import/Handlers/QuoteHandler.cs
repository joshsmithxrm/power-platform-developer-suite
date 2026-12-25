using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;

namespace PPDS.Migration.Import.Handlers
{
    /// <summary>
    /// Handles state transitions for quote records.
    /// Won quotes use WinQuote; closed quotes use CloseQuote.
    /// </summary>
    internal class QuoteHandler : IRecordTransformer, IStateTransitionHandler, IUnsetStateHandler
    {
        /// <inheritdoc />
        public bool CanHandle(string entityLogicalName)
            => entityLogicalName.Equals("quote", StringComparison.OrdinalIgnoreCase);

        /// <inheritdoc />
        public Entity Transform(Entity record, ImportContext context)
        {
            // statecode/statuscode already stripped by TieredImporter before Transform is called
            return record;
        }

        /// <inheritdoc />
        public string UnsetStates => "Active";

        /// <inheritdoc />
        public bool IsStateNotSet(Entity record) // A new quote is a draft, not active
            => record.GetAttributeValue<OptionSetValue>("statecode")?.Value == 1;

        /// <inheritdoc />
        public StateTransitionData? GetTransition(Entity record, ImportContext context)
        {
            var stateCode = record.GetAttributeValue<OptionSetValue>("statecode")?.Value ?? 0;
            var statusCode = record.GetAttributeValue<OptionSetValue>("statuscode")?.Value ?? -1;

            return stateCode switch
            {
                0 or 1 => null, // Draft (0), or Active (1), which is not set: see IsStateNotSet
                2 => new StateTransitionData // Won
                {
                    EntityName = "quote",
                    RecordId = record.Id,
                    StateCode = stateCode,
                    StatusCode = statusCode,
                    SdkMessage = "WinQuote",
                    MessageData = new Dictionary<string, object>
                    {
                        ["QuoteClose"] = new Entity("quoteclose")
                        {
                            ["quoteid"] = new EntityReference("quote", record.Id),
                            ["subject"] = "Won (migrated)"
                        },
                        ["Status"] = new OptionSetValue(statusCode)
                    }
                },
                3 => new StateTransitionData // Closed
                {
                    EntityName = "quote",
                    RecordId = record.Id,
                    StateCode = stateCode,
                    StatusCode = statusCode,
                    SdkMessage = "CloseQuote",
                    MessageData = new Dictionary<string, object>
                    {
                        ["QuoteClose"] = new Entity("quoteclose")
                        {
                            ["quoteid"] = new EntityReference("quote", record.Id),
                            ["subject"] = "Closed (migrated)"
                        },
                        ["Status"] = new OptionSetValue(statusCode)
                    }
                },
                _ => new StateTransitionData
                {
                    EntityName = "quote",
                    RecordId = record.Id,
                    StateCode = stateCode,
                    StatusCode = statusCode
                }
            };
        }
    }
}
