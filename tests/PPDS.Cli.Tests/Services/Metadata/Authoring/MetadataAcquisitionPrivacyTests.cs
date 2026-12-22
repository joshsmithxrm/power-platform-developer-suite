using Moq;
using PPDS.Auth.Credentials;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// The text of a failed sign-in stays in the inner exception: a metadata write that cannot get a connection shows a fixed message.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MetadataAcquisitionPrivacyTests
{
    [Theory]
    [InlineData("credential", ErrorCodes.Auth.InvalidCredentials, false)]
    [InlineData("custom-credential", "Synthetic.ProviderCode", false)]
    [InlineData("expired", ErrorCodes.Auth.Expired, true)]
    [InlineData("permission", ErrorCodes.Auth.InsufficientPermissions, false)]
    public async Task RawAuthDetail_StaysInTheCause_AndOutOfTheMessage(string kind, string expectedCode, bool requiresReauthentication)
    {
        const string marker = "SYNTHETIC_PRIVATE_AUTHENTICATION_DETAIL";
        Exception original = kind switch
        {
            "credential" => new AuthenticationException(marker),
            "custom-credential" => new AuthenticationException(marker, expectedCode),
            _ => new DataverseAuthenticationException(marker, requiresReauthentication)
        };
        var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
        pool.Setup(p => p.GetClientAsync(null, null, CancellationToken.None)).ThrowsAsync(original);
        var guard = new Mock<IShakedownGuard>(MockBehavior.Strict);
        guard.Setup(g => g.EnsureCanMutate("metadata.option.add"));
        var service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), guard.Object, baseLanguage: new FixedOrganizationBaseLanguage(1033));

        var error = await Assert.ThrowsAsync<PpdsAuthException>(() => service.AddOptionValueAsync(new AddOptionValueRequest
        {
            SolutionUniqueName = "FixtureSolution", OptionSetName = "fixture_choice", Label = "Fixture", Value = 77
        }));
        Assert.Same(original, error.InnerException);
        Assert.Equal(expectedCode, error.ErrorCode);
        Assert.Equal(ExitCodes.AuthError, ExceptionMapper.ToExitCode(error));
        Assert.Equal(requiresReauthentication, error.RequiresReauthentication);
        Assert.Equal("Could not acquire a Dataverse connection.", error.UserMessage);
        Assert.DoesNotContain(marker, ExceptionMapper.Map(error).Message);
        pool.Verify(p => p.GetClientAsync(null, null, CancellationToken.None), Times.Once);
        pool.VerifyNoOtherCalls();
        guard.Verify(g => g.EnsureCanMutate("metadata.option.add"), Times.Once);
        guard.VerifyNoOtherCalls();
    }
}
