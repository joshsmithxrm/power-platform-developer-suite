using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;

namespace PPDS.Migration.Import
{
    /// <summary>
    /// Sends one write of a table or lookup that is written one record at a time. When the sign-in service does not answer,
    /// the request was not sent, so it is tried again as a bulk write is, and then stops the import (#2395).
    /// </summary>
    internal static class SingleWrite
    {
        private const int Attempts = 3;

        internal static async Task<OrganizationResponse> SendAsync(
            IPooledClient client, Func<Task<OrganizationResponse>> send, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await send().ConfigureAwait(false);
                }
                catch (Exception ex) when (AuthenticationErrorDetector.IsTokenFailure(ex) && !AuthenticationErrorDetector.IsAuthenticationFailure(ex))
                {
                    if (attempt == Attempts)
                        throw new DataverseConnectionException(client.ConnectionName, AuthenticationErrorDetector.GetUserMessage(ex), ex);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Whether a write failed because there is no sign-in, so that every later one would fail the same way.</summary>
        internal static bool IsStop(Exception error) =>
            AuthenticationErrorDetector.IsAuthenticationFailure(error) || AuthenticationErrorDetector.IsTokenFailure(error);
    }
}
