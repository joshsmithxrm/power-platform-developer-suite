using System.Net.Http;
using System.Net.Sockets;
using System.ServiceModel;
using Microsoft.Xrm.Sdk;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;

namespace PPDS.Cli.Services.WebResources;

/// <summary>
/// Tells a web resource that does not exist apart from a read that failed, and turns a failed read into a
/// <see cref="PpdsException"/> whose code says what went wrong (#2010).
/// </summary>
/// <remarks>
/// Throttling is not retried here, and nothing retries it on this path: these reads call the pooled client
/// directly, which records a service-protection fault and rethrows it (the retry loop is in
/// <c>DataverseConnectionPool.ExecuteAsync</c>, which this path does not use), so one throttled request fails the
/// read at once, as it did before #2010. A cancellation the caller asked for is left as it is.
/// </remarks>
internal static class WebResourceReadFailure
{
    /// <summary>
    /// Dataverse's language-independent "object does not exist" fault code (ObjectDoesNotExist, 0x80040217), which a
    /// retrieve of a record id that does not exist returns.
    /// </summary>
    internal const int ObjectDoesNotExistErrorCode = unchecked((int)0x80040217);

    /// <summary>
    /// Dataverse's "missing privilege" fault code (PrivilegeDenied, 0x80040220), for example "Principal user is
    /// missing prvReadWebResource privilege". The shared <see cref="AuthenticationErrorDetector"/> does not list it,
    /// so the pooled client passes it on as a plain fault.
    /// </summary>
    internal const int PrivilegeDeniedErrorCode = unchecked((int)0x80040220);

    /// <summary>
    /// True only when Dataverse answered that the record does not exist: the fault itself, or the fault wrapped as an
    /// inner exception by the SDK.
    /// </summary>
    internal static bool IsDoesNotExist(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is FaultException<OrganizationServiceFault> { Detail.ErrorCode: ObjectDoesNotExistErrorCode })
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTooManyRequests(Exception ex)
        => ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
           || ex.InnerException is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };

    /// <summary>
    /// The <see cref="PpdsException"/> to throw for a failed read, or null when <paramref name="ex"/> should
    /// propagate unchanged (a cancellation the caller asked for, an exception that already carries a PPDS code,
    /// or a failure that is not a Dataverse or connection failure).
    /// </summary>
    /// <param name="ex">The exception the read threw.</param>
    /// <param name="what">What was being read, for the message, for example "the unpublished content of the web resource".</param>
    /// <param name="cancellationToken">The caller's token: a cancellation it requested stays a cancellation.</param>
    internal static PpdsException? Translate(Exception ex, string what, CancellationToken cancellationToken)
    {
        switch (ex)
        {
            case PpdsException:
                return null;

            case OperationCanceledException when cancellationToken.IsCancellationRequested:
                return null;

            // Cancelled without the caller asking: the HTTP request or the pool wait timed out.
            case OperationCanceledException:
            case TimeoutException:
                return new PpdsException(ErrorCodes.Connection.Timeout,
                    $"Reading {what} timed out. Try again.", ex);

            case ServiceProtectionException:
            case FaultException<OrganizationServiceFault> throttled
                when ServiceProtectionException.IsServiceProtectionError(throttled.Detail.ErrorCode):
            case var _ when IsTooManyRequests(ex):
                return new PpdsException(ErrorCodes.Connection.Throttled,
                    $"Dataverse is limiting requests (service protection), so {what} could not be read. Wait and try again.", ex);

            case FaultException<OrganizationServiceFault> { Detail.ErrorCode: PrivilegeDeniedErrorCode }:
                return Denied(what, ex);

            case DataverseAuthenticationException { RequiresReauthentication: true }:
                return Expired(what, ex);

            case DataverseAuthenticationException:
                return Denied(what, ex);

            case var _ when AuthenticationErrorDetector.IsAuthenticationFailure(ex):
                return AuthenticationErrorDetector.RequiresReauthentication(ex) ? Expired(what, ex) : Denied(what, ex);

            // Any other fault: Dataverse answered, but with an error this class does not classify.
            case FaultException:
                return new PpdsException(ErrorCodes.External.ServiceUnavailable,
                    $"Dataverse returned an error, so {what} could not be read.", ex);

            case DataverseConnectionException:
            case HttpRequestException:
            case SocketException:
            case CommunicationException:
            case var _ when ex.InnerException is HttpRequestException or SocketException:
                return new PpdsException(ErrorCodes.Connection.Failed,
                    $"Could not reach Dataverse, so {what} could not be read. Check the connection and try again.", ex);

            default:
                return null;
        }
    }

    private static PpdsAuthException Expired(string what, Exception ex)
        => new(ErrorCodes.Auth.Expired,
            $"The sign-in has expired, so {what} could not be read. Sign in again and retry.", ex)
        {
            RequiresReauthentication = true
        };

    private static PpdsAuthException Denied(string what, Exception ex)
        => new(ErrorCodes.Auth.InsufficientPermissions,
            $"The signed-in user is not allowed to read {what}.", ex);
}
