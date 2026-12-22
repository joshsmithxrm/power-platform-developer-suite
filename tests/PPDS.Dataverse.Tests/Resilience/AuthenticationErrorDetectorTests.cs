using System.Net;
using System.Net.Http;
using System.ServiceModel;
using System.ServiceModel.Security;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Dataverse.Tests.Resilience;

public class AuthenticationErrorDetectorTests
{
    [Theory]
    [InlineData("The contract of this account has expired")]
    [InlineData("The token has expired")]
    [InlineData("The security token could not be validated")]
    [InlineData("AADSTS70043: the credential is invalid")]
    [InlineData("Authentication failed for the external service; authorization is missing")]
    // GH #2162: an assembly's full name in a refused plug-in upload.
    [InlineData("Plug-in type Handler is missing from Contoso, Version=1.0.0.0, Culture=neutral, PublicKeyToken=fdf4d501f4456e6c")]
    [InlineData("Public assembly must have public key token.")]
    public void TextOfAFault_DoesNotMakeItASignInFailure(string message)
    {
        // IsvAborted: a plug-in refused the record and wrote the text (#2380).
        var fault = Fault(unchecked((int)0x80040265), message);

        AuthenticationErrorDetector.IsAuthenticationFailure(fault).Should().BeFalse();
        AuthenticationErrorDetector.RequiresReauthentication(fault).Should().BeFalse();
    }

    [Theory]
    [InlineData(0x8004A100u, true, true)] // InvalidAuthTicket
    [InlineData(0x8004A101u, true, true)] // ExpiredAuthTicket
    [InlineData(0x8004A102u, true, true)] // BadAuthTicket
    [InlineData(0x8004A103u, true, true)] // InsufficientAuthTicket
    [InlineData(0x8004A105u, true, true)] // TamperedAuthTicket
    [InlineData(0x80041D50u, true, true)] // InvalidOAuthToken
    [InlineData(0x80041D52u, true, true)] // ExpiredOAuthToken
    [InlineData(0x80044300u, true, true)] // MissingCrmAuthenticationToken
    [InlineData(0x80044302u, true, true)] // RequestIsNotAuthenticated
    [InlineData(0x8004A112u, true, false)] // SystemUserDisabled
    [InlineData(0x80044190u, false, false)] // UnableToLoadPluginType, once listed here as "User is disabled"
    [InlineData(0x80040220u, false, false)] // PrivilegeDenied, for one table or record
    public void CodeOfAFault_Decides(uint code, bool signIn, bool signInAgain)
    {
        var fault = Fault(unchecked((int)code), "Any text");

        AuthenticationErrorDetector.IsAuthenticationFailure(fault).Should().Be(signIn);
        AuthenticationErrorDetector.RequiresReauthentication(fault).Should().Be(signInAgain);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Request failed", true, true)]
    [InlineData(HttpStatusCode.Forbidden, "Request failed", true, false)]
    [InlineData(HttpStatusCode.BadGateway, "Request 401403 failed", false, false)] // the status is known, so the text is not read
    [InlineData(null, "Response status code does not indicate success: 401 (Unauthorized).", true, true)]
    [InlineData(null, "Response status code does not indicate success: 403 (Forbidden).", true, false)]
    [InlineData(null, "No such host is known.", false, false)]
    public void HttpStatus_Decides(HttpStatusCode? status, string message, bool signIn, bool signInAgain)
    {
        var http = new HttpRequestException(message, null, status);
        foreach (var failure in new Exception[] { http, new CommunicationException("Failed", http) })
        {
            AuthenticationErrorDetector.IsAuthenticationFailure(failure).Should().Be(signIn);
            AuthenticationErrorDetector.RequiresReauthentication(failure).Should().Be(signInAgain);
        }
    }

    [Fact]
    public void RejectedToken_IsASignInFailure()
    {
        var failure = new MessageSecurityException("The HTTP request is unauthorized");

        AuthenticationErrorDetector.IsAuthenticationFailure(failure).Should().BeTrue();
        AuthenticationErrorDetector.RequiresReauthentication(failure).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailureAPooledClientHandsOn_KeepsItsMeaning(bool signInAgain)
    {
        var failure = new DataverseAuthenticationException("Any text", signInAgain, new MessageSecurityException("Any text"));

        AuthenticationErrorDetector.IsAuthenticationFailure(failure).Should().BeTrue();
        AuthenticationErrorDetector.RequiresReauthentication(failure).Should().Be(signInAgain);
    }

    private static FaultException<OrganizationServiceFault> Fault(int code, string message) =>
        new(new OrganizationServiceFault { ErrorCode = code, Message = message }, new FaultReason(message));
}
