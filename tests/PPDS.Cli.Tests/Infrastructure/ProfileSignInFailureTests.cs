using PPDS.Auth.Credentials;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// PPDS.Dataverse recognises the sign-in exception of PPDS.Auth by its name, because it does not reference that package.
/// This fails when the exception is renamed or moved (#2395).
/// </summary>
public sealed class ProfileSignInFailureTests
{
    [Fact]
    public void SignInExceptionOfAProfile_StopsABulkWrite()
    {
        var failure = new AuthenticationException("The saved sign-in has expired.");

        Assert.True(AuthenticationErrorDetector.IsTokenFailure(failure));
        Assert.True(AuthenticationErrorDetector.IsAuthenticationFailure(failure));
        Assert.True(AuthenticationErrorDetector.RequiresReauthentication(failure));
        Assert.Equal(failure.Message, AuthenticationErrorDetector.GetUserMessage(failure));
    }
}
