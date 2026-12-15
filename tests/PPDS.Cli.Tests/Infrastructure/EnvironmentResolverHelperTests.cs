using FluentAssertions;
using PPDS.Auth.Discovery;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>
/// The discovery-list step of <c>--environment &lt;name&gt;</c> on every connecting command
/// (<see cref="ProfileServiceFactory"/> resolves a name or ID through <see cref="EnvironmentResolverHelper"/>) (#1834).
/// </summary>
[Trait("Category", "Unit")]
public class EnvironmentResolverHelperTests
{
    private static readonly IReadOnlyList<DiscoveredEnvironment> Environments =
    [
        new() { FriendlyName = "Contoso Latest", UniqueName = "unqlatest", ApiUrl = "https://contoso-latest.crm.dynamics.com" },
        new() { FriendlyName = "Contoso Dev", UniqueName = "unqdev", ApiUrl = "https://contoso-dev.crm.dynamics.com" },
        new() { FriendlyName = "Sales", UniqueName = "unqsales1", ApiUrl = "https://sales-one.crm.dynamics.com" },
        new() { FriendlyName = "Sales", UniqueName = "unqsales2", ApiUrl = "https://sales-two.crm.dynamics.com" },
    ];

    [Theory]
    [InlineData("test")]
    [InlineData("Latest")]
    public void PartialIdentifier_IsRefusedAsNotFound_ListingTheNearMatch(string identifier)
    {
        var act = () => EnvironmentResolverHelper.ResolveExact(Environments, identifier, label: null);

        var ex = act.Should().Throw<PpdsException>().Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Connection.EnvironmentNotFound);
        ex.UserMessage.Should().Contain("Contoso Latest (https://contoso-latest.crm.dynamics.com)");
    }

    [Fact]
    public void DuplicateName_IsRefusedAsAmbiguous_ListingBoth()
    {
        var act = () => EnvironmentResolverHelper.ResolveExact(Environments, "sales", label: "target");

        var ex = act.Should().Throw<PpdsException>().Which;
        ex.ErrorCode.Should().Be(ErrorCodes.Connection.AmbiguousEnvironment);
        ex.UserMessage.Should().StartWith("Target environment: ")
            .And.Contain("Sales (https://sales-one.crm.dynamics.com)")
            .And.Contain("Sales (https://sales-two.crm.dynamics.com)");
    }

    [Theory]
    [InlineData("Contoso Dev")]
    [InlineData("unqdev")]
    [InlineData("contoso-dev.crm.dynamics.com")]
    [InlineData("https://contoso-dev.crm.dynamics.com/")]
    public void ExactIdentifier_Resolves(string identifier)
    {
        EnvironmentResolverHelper.ResolveExact(Environments, identifier, label: null)
            .ApiUrl.Should().Be("https://contoso-dev.crm.dynamics.com");
    }
}
