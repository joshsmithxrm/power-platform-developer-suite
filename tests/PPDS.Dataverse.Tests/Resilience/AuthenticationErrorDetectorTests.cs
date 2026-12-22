using System.ServiceModel;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Dataverse.Tests.Resilience;

public class AuthenticationErrorDetectorTests
{
    [Theory]
    // GH #2162: an assembly's full name in a refused plug-in upload is not about signing in.
    [InlineData("Plug-in type Handler is missing from Contoso, Version=1.0.0.0, Culture=neutral, PublicKeyToken=fdf4d501f4456e6c", false)]
    [InlineData("Public assembly must have public key token.", false)]
    [InlineData("The security token could not be validated", true)]
    [InlineData("The token has expired", true)]
    [InlineData("Authentication failed for Contoso, PublicKeyToken=fdf4d501f4456e6c", true)]
    [InlineData("The access token was rejected for Contoso, PublicKeyToken=fdf4d501f4456e6c", true)]
    public void FaultMessage_IsAnAuthenticationFailureOnlyWhenItIsAboutSigningIn(string message, bool expected)
    {
        var fault = new FaultException<OrganizationServiceFault>(
            new OrganizationServiceFault { ErrorCode = -1, Message = message }, new FaultReason(message));

        AuthenticationErrorDetector.IsAuthenticationFailure(fault).Should().Be(expected);
    }
}
