using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Security;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import.Handlers
{
    /// <summary>
    /// Publishes duplicate detection rules after import, except those that the file has as unpublished.
    /// </summary>
    /// <remarks>
    /// A rule needs no change before it is written. <c>baseentityname</c> and <c>matchingentityname</c> name its tables, and
    /// Dataverse sets the type codes from them. The type code columns are read-only, so they are never sent.
    /// </remarks>
    internal class DuplicateRuleHandler : IPostImportHandler
    {
        private readonly IDataverseConnectionPool _connectionPool;
        private readonly ILogger<DuplicateRuleHandler>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="DuplicateRuleHandler"/> class.
        /// </summary>
        /// <param name="connectionPool">The Dataverse connection pool.</param>
        /// <param name="logger">Optional logger.</param>
        public DuplicateRuleHandler(IDataverseConnectionPool connectionPool, ILogger<DuplicateRuleHandler>? logger = null)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _logger = logger;
        }

        /// <inheritdoc />
        public bool CanHandle(string entityLogicalName)
            => entityLogicalName.Equals("duplicaterule", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the rules that are unpublished in the file. A rule that is being published (status 1) isn't one of them,
        /// nor is a rule of which the file has neither state nor status. A package that PPDS exports has the status
        /// (0 for unpublished) but not the state of this table, so the status alone is enough.
        /// </summary>
        internal static HashSet<Guid> UnpublishedInFile(string entityLogicalName, ImportContext context)
        {
            const int unpublishedState = 0, unpublishedStatus = 0, publishingStatus = 1;
            static bool Unpublished(Entity rule)
            {
                var state = rule.GetAttributeValue<OptionSetValue>("statecode")?.Value;
                var status = rule.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
                return status != publishingStatus
                    && (state == unpublishedState || (state == null && status == unpublishedStatus));
            }


            return entityLogicalName.Equals("duplicaterule", StringComparison.OrdinalIgnoreCase)
                && context.Data.EntityData.TryGetValue(entityLogicalName, out var rows)
                ? rows.Where(Unpublished).Select(rule => rule.Id).ToHashSet()
                : [];
        }

        /// <inheritdoc />
        public async Task ExecuteAsync(string entityLogicalName, ImportContext context, CancellationToken cancellationToken)
        {
            var rules = context.IdMappings.GetMappingsForEntity("duplicaterule");
            if (rules == null || rules.Count == 0) return;

            var unpublished = UnpublishedInFile(entityLogicalName, context);
            foreach (var (sourceId, targetId) in rules)
            {
                if (!context.TryGetWrittenId(entityLogicalName, sourceId, out var confirmedId) || confirmedId != targetId)
                    continue;
                if (unpublished.Contains(sourceId))
                {
                    _logger?.LogInformation("Duplicate rule {RuleId} is unpublished in the file, so it is not published", targetId);
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                var started = false;
                IPooledClient? client = null;
                try
                {
                    client = await _connectionPool.GetClientAsync(null, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var request = new OrganizationRequest("PublishDuplicateRule")
                    {
                        ["DuplicateRuleId"] = targetId
                    };
                    started = true;
                    context.Publications.Start();
                    await client.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
                    context.Publications.Settle();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!started)
                        context.Publications.Start();
                    context.Publications.Settle();
                    _logger?.LogWarning(ex, "Failed to publish duplicate rule {RuleId}", targetId);
                    context.HandlerErrors.Enqueue(new MigrationError
                    {
                        Phase = MigrationPhase.ProcessingStateTransitions,
                        EntityLogicalName = entityLogicalName,
                        RecordId = sourceId,
                        Message = "Duplicate rule was not published: " + ConnectionStringRedactor.RedactExceptionMessage(ex.Message)
                    });
                }
                finally
                {
                    if (client != null)
                        await ClientRelease.ReleaseAsync(client, _logger).ConfigureAwait(false);
                }
            }
        }
    }
}
