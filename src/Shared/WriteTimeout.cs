using System;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;

namespace PPDS.Internal;

/// <summary>Typed evidence that a dispatched write may lack a response.</summary>
internal static class WriteTimeout
{
    internal static bool IsUnconfirmed(Exception error)
    {
        // Follow only transport wrappers. A Dataverse fault is a server response, even when
        // its text or inner exception mentions a timeout.
        while (error is HttpRequestException or IOException && error.InnerException is { } inner)
        {
            error = inner;
        }

        return error is TimeoutException or OperationCanceledException
            or SocketException { SocketErrorCode: SocketError.TimedOut };
    }
}
