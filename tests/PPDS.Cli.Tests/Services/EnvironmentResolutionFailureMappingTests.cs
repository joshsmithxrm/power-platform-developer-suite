using FluentAssertions;
using PPDS.Auth;
using PPDS.Auth.Discovery;
using PPDS.Cli.Commands.Serve.Handlers;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Environment;
using PPDS.Cli.Services.Profile;
using Xunit;

namespace PPDS.Cli.Tests.Services;

/// <summary>
/// How each surface reports a failed environment resolution (#1834): an identifier that names more than one
/// environment exactly is <c>Connection.AmbiguousEnvironment</c>, not a not-found error.
/// </summary>
[Trait("Category", "Unit")]
public class EnvironmentResolutionFailureMappingTests
{
    private static readonly EnvironmentResolutionResult Ambiguous = EnvironmentResolutionResult.Failed(
        "Multiple environments match 'Sales' exactly:\n  - Sales (https://a.crm.dynamics.com)\n  - Sales (https://b.crm.dynamics.com)",
        AuthErrorCodes.EnvironmentAmbiguous);

    private static readonly EnvironmentResolutionResult NotFound = EnvironmentResolutionResult.Failed(
        "Environment 'test' not found. Near matches (not selected):\n  - Contoso Latest (https://contoso-latest.crm.dynamics.com)",
        AuthErrorCodes.EnvironmentNotFound);

    [Fact]
    public void DaemonEnvSelect_Ambiguous_IsAmbiguousEnvironment()
    {
        var ex = RpcMethodHandler.EnvSelectFailure(Ambiguous, "Sales");

        ex.StructuredErrorCode.Should().Be(ErrorCodes.Connection.AmbiguousEnvironment);
        ex.Message.Should().Contain("https://a.crm.dynamics.com").And.Contain("https://b.crm.dynamics.com");
    }

    [Fact]
    public void DaemonEnvSelect_NotFound_StaysEnvironmentNotFound()
    {
        RpcMethodHandler.EnvSelectFailure(NotFound, "test").StructuredErrorCode
            .Should().Be(ErrorCodes.Connection.EnvironmentNotFound);
    }

    [Fact]
    public void ProfileUpdate_Ambiguous_IsAmbiguousEnvironment()
    {
        var ex = ProfileService.ResolutionFailure(Ambiguous);

        ex.ErrorCode.Should().Be(ErrorCodes.Connection.AmbiguousEnvironment);
        ex.UserMessage.Should().Contain("https://b.crm.dynamics.com");
    }

    [Fact]
    public void ProfileUpdate_NotFound_StaysEnvironmentNotFound()
    {
        ProfileService.ResolutionFailure(NotFound).ErrorCode.Should().Be(ErrorCodes.Connection.EnvironmentNotFound);
    }

    [Fact]
    public void ProfileCreate_PartialName_IsEnvironmentNotFound_ListingNearMatch()
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { FriendlyName = "Contoso Latest", UniqueName = "unqlatest", ApiUrl = "https://contoso-latest.crm.dynamics.com" },
        };

        var act = () => ProfileService.ResolveDiscovered(environments, "test");

        var ex = act.Should().Throw<PpdsException>().Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Connection.EnvironmentNotFound);
        ex.UserMessage.Should().Contain("Contoso Latest (https://contoso-latest.crm.dynamics.com)");
    }

    [Fact]
    public void ProfileCreate_DuplicateName_IsAmbiguousEnvironment()
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { FriendlyName = "Sales", UniqueName = "unq1", ApiUrl = "https://a.crm.dynamics.com" },
            new() { FriendlyName = "Sales", UniqueName = "unq2", ApiUrl = "https://b.crm.dynamics.com" },
        };

        var act = () => ProfileService.ResolveDiscovered(environments, "sales");

        act.Should().Throw<PpdsException>().Which.ErrorCode.Should().Be(ErrorCodes.Connection.AmbiguousEnvironment);
    }

    [Fact]
    public void EnvironmentService_Ambiguous_IsAmbiguousEnvironment()
    {
        var ex = EnvironmentService.ResolutionFailure(Ambiguous, "Sales");

        ex.Should().NotBeOfType<PpdsNotFoundException>();
        ex.ErrorCode.Should().Be(ErrorCodes.Connection.AmbiguousEnvironment);
    }
}
