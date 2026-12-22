using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.ServiceModel;
using System.ServiceModel.Security;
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
public static class AuthenticationErrorDetector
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
    private const int SignedInUserDisabled = unchecked((int)0x8004A112);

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
        _ => HasStatus(exception, HttpStatusCode.Unauthorized, "401", "unauthorized")
    };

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
