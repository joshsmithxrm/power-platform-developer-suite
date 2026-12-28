using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Progress;

namespace PPDS.Migration.Import
{
    internal static class ClientRelease
    {
        /// <summary>
        /// Releases a client after the outcome of its request is recorded. A failed release says nothing about that
        /// outcome, so it is only logged. A cancellation or a failure of this import's own report still stops the step.
        /// </summary>
        internal static async Task ReleaseAsync(IPooledClient client, ILogger? logger)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ImportOutputManager.WriteFailure))
            {
                logger?.LogDebug(ex, "Failed to release a client after its request was answered");
            }
        }
    }
}
