using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.ServiceModel;
using System.ServiceModel.Security;
using Azure;
using Azure.Identity;
using FluentAssertions;
using Microsoft.Identity.Client;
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
    [InlineData(0x80040225u, false, false)] // a user the message names is disabled, who need not be the caller
    [InlineData(0x8004D24Bu, false, false)] // ... has no licence
    [InlineData(0x8004D24Du, false, false)] // ... has no licence and is disabled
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
    public void TokenThatCannotBeObtained_IsASignInFailure()
    {
        var refused = new MsalUiRequiredException("invalid_grant", "AADSTS700082: The refresh token has expired.");
        foreach (var failure in new Exception[]
                 {
                     refused, new MsalServiceException("invalid_client", "AADSTS7000222: The client secret has expired."),
                     new AuthenticationFailedException("ClientSecretCredential authentication failed:", refused),
                     new CredentialUnavailableException("No managed identity"), new InvalidOperationException("Any text", refused)
                 })
        {
            AuthenticationErrorDetector.IsTokenFailure(failure).Should().BeTrue();
            AuthenticationErrorDetector.IsAuthenticationFailure(failure).Should().BeTrue();
            AuthenticationErrorDetector.RequiresReauthentication(failure).Should().BeTrue();
            AuthenticationErrorDetector.GetUserMessage(failure).Should().Contain("could not be renewed").And.NotContain("AADSTS");
        }
    }

    [Fact]
    public void SignInServiceThatDoesNotAnswer_IsNotASignInFailure()
    {
        var down = new MsalServiceException("service_not_available", "Service is unavailable", 503, new HttpRequestException("Failed")) { IsRetryable = true };
        var noRoute = new RequestFailedException("No such host is known.", new HttpRequestException("No such host is known.", new SocketException(11001)));
        foreach (var failure in new Exception[]
                 {
                     down, new AuthenticationFailedException("Failed", down),
                     // The network error at the depths where Azure.Identity and the PPDS.Auth providers around it leave it.
                     new AuthenticationFailedException("Failed", noRoute),
                     new AuthenticationFailedException("Failed", new AggregateException(noRoute)),
                     new AuthenticationFailedException("Failed", new RequestFailedException(503, "Down")),
                     new AuthenticationFailedException("Failed", new AuthenticationFailedException("Failed", down)),
                     new AuthenticationFailedException("Failed", new TaskCanceledException("Timed out")),
                     new MsalServiceException("request_timeout", "Timed out", 408)
                 })
        {
            AuthenticationErrorDetector.GetUserMessage(failure).Should().Contain("did not answer or is busy").And.NotContain("secret");
            AuthenticationErrorDetector.IsTokenFailure(failure).Should().BeTrue();
            AuthenticationErrorDetector.IsAuthenticationFailure(failure).Should().BeFalse();
            AuthenticationErrorDetector.RequiresReauthentication(failure).Should().BeFalse();
        }
    }

    [Fact]
    public void RefusalOfTheSignInService_IsASignInFailure_WhateverIsInsideIt()
    {
        foreach (var failure in new Exception[]
                 {
                     new AuthenticationFailedException("Failed", new RequestFailedException(400, "invalid_client", new IOException("Failed"))),
                     new AuthenticationFailedException("Failed", new MsalServiceException("invalid_client", "Expired", 401, new HttpRequestException("Failed")))
                 })
        {
            AuthenticationErrorDetector.IsAuthenticationFailure(failure).Should().BeTrue();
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
