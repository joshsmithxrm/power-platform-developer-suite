using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.ServiceModel;
using System.ServiceModel.Security;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;

namespace PPDS.Internal;

/// <summary>Classifies transport failures after dispatch, when resending could repeat a write.</summary>
internal static class WriteTransport
{
    /// <summary>Whether a request may have reached the server although no answer came back.</summary>
    /// <remarks>
    /// Do not use this for a request without a body, such as a DELETE, on a reused connection. When the server closes that
    /// connection, HttpClient itself sends the request again on a new one and reports only the failure of the second attempt,
    /// so a request that arrived can look like one that was not sent. SOAP writes always have a body.
    /// </remarks>
    internal static bool IsUnconfirmed(Exception error)
    {
        // Without a token the request is not sent, whatever the token request itself failed with.
        if (AuthenticationErrorDetector.IsTokenFailure(error)) return false;

        var transportFailure = false;
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            switch (cause)
            {
                // The server answered, or the transport failed before it could send the request.
                case FaultException or MessageSecurityException or ServerTooBusyException:
                case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests }:
                case EndpointNotFoundException or AuthenticationException:
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                    or HttpRequestError.ProxyTunnelError or HttpRequestError.SecureConnectionError }:
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.ConnectionRefused }:
                    return false;

                case CommunicationException or HttpRequestException or IOException or SocketException
                    or DataverseConnectionException or OperationCanceledException or TimeoutException:
                    transportFailure = true;
                    break;
            }
        }

        return transportFailure;
    }

    /// <summary>
    /// As <see cref="IsUnconfirmed"/>, for one request that changes data: an HTTP status below 500 is an answer too, except
    /// 408, and without a pooled client nothing was sent.
    /// </summary>
    internal static bool IsUnanswered(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is PoolExhaustedException
                or HttpRequestException { StatusCode: < HttpStatusCode.InternalServerError and not HttpStatusCode.RequestTimeout })
                return false;
        }

        return IsUnconfirmed(error);
    }
}
