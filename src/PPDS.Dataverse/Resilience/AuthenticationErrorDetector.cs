using System;
using System.IO;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.ServiceModel;
using System.ServiceModel.Security;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;

namespace PPDS.Dataverse.Resilience;

/// <summary>
/// Detects authentication and authorization failures from Dataverse operations.
/// </summary>
/// <remarks>
/// <para>
/// This class distinguishes between two types of auth failures:
/// </para>
/// <list type="bullet">
/// <item>
/// <term>Token failures</term>
/// <description>
/// The authentication context itself is broken (token expired, credential invalid).
/// Requires re-authentication and seed invalidation.
/// </description>
/// </item>
/// <item>
/// <term>Permission failures</term>
/// <description>
/// Authentication is valid but user lacks required privileges.
/// Does not require re-authentication.
/// </description>
/// </item>
/// </list>
/// </remarks>
internal static class AuthenticationErrorDetector
{
    // Names and meanings: https://learn.microsoft.com/power-apps/developer/data-platform/reference/web-service-error-codes
    private static readonly HashSet<int> SignInErrorCodes =
    [
        unchecked((int)0x8004A100), // InvalidAuthTicket
        unchecked((int)0x8004A101), // ExpiredAuthTicket
        unchecked((int)0x8004A102), // BadAuthTicket
        unchecked((int)0x8004A103), // InsufficientAuthTicket
        unchecked((int)0x8004A105), // TamperedAuthTicket
        unchecked((int)0x80041D50), // InvalidOAuthToken
        unchecked((int)0x80041D52), // ExpiredOAuthToken
        unchecked((int)0x80044300), // MissingCrmAuthenticationToken
        unchecked((int)0x80044302), // RequestIsNotAuthenticated
    ];

    // SystemUserDisabled: signing in again does not help.
    // Not here: 0x80040225 (user disabled), 0x8004D24B and 0x8004D24D (no licence). They name a user by ID, who can be the
    // owner a request runs as or the one it assigns a record to, so they stay errors of the records (#2395).
    private const int SignedInUserDisabled = unchecked((int)0x8004A112);

    // PPDS.Auth throws it from the token provider it gives to the Dataverse client. This package does not reference PPDS.Auth.
    private const string ProfileSignInException = "PPDS.Auth.Credentials.AuthenticationException";

    /// <summary>
    /// Checks if an exception indicates an authentication or authorization failure.
    /// </summary>
    /// <remarks>
    /// Decided by the exception's type, the server's error code or the HTTP status. The text of a fault does not count: a
    /// plug-in can write any text, such as "The contract of this account has expired" (#2380). A fault for one record or
    /// table, such as a missing privilege, is not a failure of the sign-in either.
    /// </remarks>
    /// <param name="exception">The exception to check.</param>
    /// <returns>True if this is an authentication or authorization failure.</returns>
    public static bool IsAuthenticationFailure(Exception exception) =>
        RequiresReauthentication(exception)
        || exception is DataverseAuthenticationException
        || exception is FaultException<OrganizationServiceFault> { Detail.ErrorCode: SignedInUserDisabled }
        || HasStatus(exception, HttpStatusCode.Forbidden, "403", "forbidden");

    /// <summary>
    /// Checks if an exception indicates a token/credential failure that requires re-authentication.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Token failures require invalidating the cached authentication and re-authenticating.
    /// Permission failures (HTTP 403, user disabled) don't require re-authentication
    /// because the authentication is valid - the user just doesn't have access.
    /// </para>
    /// </remarks>
    /// <param name="exception">The exception to check.</param>
    /// <returns>True if this is a token failure requiring re-authentication.</returns>
    public static bool RequiresReauthentication(Exception exception) => exception switch
    {
        // What a pooled client throws in place of the failures below.
        DataverseAuthenticationException known => known.RequiresReauthentication,
        // The token wasn't sent or was rejected, for example because it expired and the refresh failed.
        MessageSecurityException => true,
        FaultException<OrganizationServiceFault> fault => SignInErrorCodes.Contains(fault.Detail.ErrorCode),
        _ => TokenFailure(exception) is { } token
            // The sign-in service did not answer or is busy: a failure of the connection, not of the sign-in.
            ? !IsSignInServiceOutage(token)
            : HasStatus(exception, HttpStatusCode.Unauthorized, "401", "unauthorized")
    };

    /// <summary>
    /// Checks if an exception says that no access token could be obtained, for example because the client secret expired or
    /// the saved sign-in was revoked. The request that needed the token was then not sent.
    /// </summary>
    /// <param name="exception">The exception to check, which can contain the failure.</param>
    /// <returns>True if the token could not be obtained.</returns>
    public static bool IsTokenFailure(Exception exception) => TokenFailure(exception) != null;

    /// <summary>
    /// Whether the token is missing because the sign-in service could not be reached, did not answer in time or is busy. The
    /// token libraries put that reason at different depths. The first answer of the service decides: once it refused the
    /// sign-in, a network error further in does not count.
    /// </summary>
    private static bool IsSignInServiceOutage(Exception tokenFailure)
    {
        for (Exception? cause = tokenFailure; cause != null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case MsalUiRequiredException:
                    return false;
                case MsalException { IsRetryable: true }:
                    return true;
                case MsalServiceException { StatusCode: > 0 } answer:
                    return IsOutage(answer.StatusCode);
                case RequestFailedException { Status: > 0 } answer:
                    return IsOutage(answer.Status);
                case HttpRequestException { StatusCode: { } status }:
                    return IsOutage((int)status);
                case HttpRequestException or SocketException or IOException or TimeoutException or TaskCanceledException:
                    return true;
            }
        }

        return false;

        static bool IsOutage(int status) => status is 408 or 429 or >= 500;
    }

    private static Exception? TokenFailure(Exception exception)
    {
        for (Exception? cause = exception; cause is not (null or FaultException); cause = cause.InnerException)
        {
            if (cause is MsalException or AuthenticationFailedException)
                return cause;
            for (var type = cause.GetType(); type != null; type = type.BaseType)
            {
                if (type.FullName == ProfileSignInException)
                    return cause;
            }
        }

        return null;
    }

    /// <summary>Whether the exception, or the one directly inside it, is an HTTP failure with this status.</summary>
    private static bool HasStatus(Exception exception, HttpStatusCode status, string number, string name)
    {
        if ((exception as HttpRequestException ?? exception.InnerException as HttpRequestException) is not { } http)
        {
            return false;
        }

        // The message is the HTTP client's own. It is read only when the exception does not carry the status.
        return http.StatusCode is { } known
            ? known == status
            : http.Message.Contains(number, StringComparison.Ordinal) || http.Message.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets a user-friendly message for an authentication failure.
    /// </summary>
    /// <param name="exception">The exception to describe.</param>
    /// <returns>A user-friendly error message.</returns>
    public static string GetUserMessage(Exception exception)
    {
        if (exception is not DataverseAuthenticationException && TokenFailure(exception) is { } token)
        {
            if (IsSignInServiceOutage(token))
                return "The sign-in could not be renewed, because the sign-in service did not answer or is busy. Try again later.";

            // PPDS.Auth writes its messages for the user. Those of the token libraries hold trace IDs.
            return token is MsalException or AuthenticationFailedException
                ? "The sign-in could not be renewed. Check that its secret, certificate or user is still valid, then sign in again."
                : token.Message;
        }

        if (RequiresReauthentication(exception))
        {
            return "Your session has expired. Please re-authenticate to continue.";
        }

        if (exception is FaultException<OrganizationServiceFault> { Detail.ErrorCode: SignedInUserDisabled })
        {
            return "Your user account has been disabled.";
        }

        return "Authentication failed. Please check your credentials and permissions.";
    }
}
