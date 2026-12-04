using FluentAssertions;
using PPDS.Auth.Discovery;
using Xunit;

namespace PPDS.Auth.Tests.Discovery;

public class EnvironmentResolverTests
{
    private readonly List<DiscoveredEnvironment> _environments;

    public EnvironmentResolverTests()
    {
        _environments = new List<DiscoveredEnvironment>
        {
            new()
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                FriendlyName = "Dev Environment",
                UniqueName = "orgdev",
                ApiUrl = "https://orgdev.crm.dynamics.com",
                UrlName = "orgdev"
            },
            new()
            {
                Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                FriendlyName = "Test Environment",
                UniqueName = "orgtest",
                ApiUrl = "https://orgtest.crm.dynamics.com",
                UrlName = "orgtest"
            },
            new()
            {
                Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                FriendlyName = "Production",
                UniqueName = "orgprod",
                ApiUrl = "https://orgprod.crm.dynamics.com",
                UrlName = "orgprod"
            }
        };
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void Resolve_NullOrWhitespace_ReturnsNull(string? identifier)
    {
        var result = EnvironmentResolver.Resolve(_environments, identifier!);

        result.Should().BeNull();
    }

    [Fact]
    public void Resolve_ByGuid_ReturnsEnvironment()
    {
        var guid = "11111111-1111-1111-1111-111111111111";

        var result = EnvironmentResolver.Resolve(_environments, guid);

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Dev Environment");
    }

    [Fact]
    public void Resolve_ByGuidNotFound_ReturnsNull()
    {
        var guid = "99999999-9999-9999-9999-999999999999";

        var result = EnvironmentResolver.Resolve(_environments, guid);

        result.Should().BeNull();
    }

    [Fact]
    public void Resolve_ByExactUrl_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "https://orgtest.crm.dynamics.com");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Fact]
    public void Resolve_ByUrlWithoutTrailingSlash_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "https://orgtest.crm.dynamics.com/");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Fact]
    public void Resolve_ByUrlCaseInsensitive_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "HTTPS://ORGTEST.CRM.DYNAMICS.COM");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Fact]
    public void Resolve_ByUniqueName_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "orgprod");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Production");
    }

    [Fact]
    public void Resolve_ByUniqueNameCaseInsensitive_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "ORGPROD");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Production");
    }

    [Fact]
    public void Resolve_ByFriendlyName_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "Production");

        result.Should().NotBeNull();
        result!.UniqueName.Should().Be("orgprod");
    }

    [Fact]
    public void Resolve_ByFriendlyNameCaseInsensitive_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.Resolve(_environments, "production");

        result.Should().NotBeNull();
        result!.UniqueName.Should().Be("orgprod");
    }

    [Fact]
    public void Resolve_ByUrlName_ReturnsEnvironment()
    {
        _environments.Add(new DiscoveredEnvironment
        {
            Id = Guid.NewGuid(),
            FriendlyName = "Sales",
            UniqueName = "unq0123456789",
            UrlName = "contoso-sales",
            ApiUrl = "https://contoso-sales.crm.dynamics.com"
        });

        var result = EnvironmentResolver.Resolve(_environments, "CONTOSO-SALES");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Sales");
    }

    [Theory]
    [InlineData("orgtest.crm.dynamics.com")]
    [InlineData("ORGTEST.CRM.DYNAMICS.COM/")]
    [InlineData("  orgtest.crm.dynamics.com  ")]
    public void Resolve_ByHostWithoutScheme_ReturnsEnvironment(string identifier)
    {
        var result = EnvironmentResolver.Resolve(_environments, identifier);

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    // #1834: every exact form keeps resolving, in any case.
    [Theory]
    [InlineData("33333333-3333-3333-3333-333333333333")]
    [InlineData("https://orgprod.crm.dynamics.com")]
    [InlineData("https://orgprod.crm.dynamics.com/")]
    [InlineData("HTTPS://ORGPROD.CRM.DYNAMICS.COM")]
    [InlineData("orgprod.crm.dynamics.com")]
    [InlineData("orgprod")]
    [InlineData("OrgProd")]
    [InlineData("Production")]
    [InlineData("PRODUCTION")]
    [InlineData(" Production ")]
    public void Resolve_EachExactForm_StillResolves(string identifier)
    {
        var result = EnvironmentResolver.Resolve(_environments, identifier);

        result.Should().NotBeNull();
        result!.UniqueName.Should().Be("orgprod");
    }

    // #1834: a part of one environment's URL used to select it ("contoso-latest" contains "test").
    [Theory]
    [InlineData("test")]
    [InlineData("latest")]
    [InlineData("contoso-lat")]
    [InlineData("crm.dynamics")]
    public void Resolve_PartialUrlMatchingOneEnvironment_ReturnsNull(string identifier)
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { FriendlyName = "Contoso Latest", UniqueName = "unqlatest", ApiUrl = "https://contoso-latest.crm.dynamics.com" },
            new() { FriendlyName = "Contoso Dev", UniqueName = "unqdev", ApiUrl = "https://contoso-dev.crm4.dynamics.com" },
        };

        var result = EnvironmentResolver.Resolve(environments, identifier);

        result.Should().BeNull();
    }

    // #1834: a part of one environment's display name used to select it.
    [Theory]
    [InlineData("Prod")]
    [InlineData("duction")]
    [InlineData("Dev")]
    public void Resolve_PartialNameMatchingOneEnvironment_ReturnsNull(string identifier)
    {
        var result = EnvironmentResolver.Resolve(_environments, identifier);

        result.Should().BeNull();
    }

    // #1834: "QA" is one environment's exact name and the start of another's: only the exact one is chosen.
    [Fact]
    public void Resolve_ExactNameThatPrefixesAnother_ReturnsTheExactOne()
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { FriendlyName = "QA Two", UniqueName = "unqqa2", ApiUrl = "https://qa2.crm.dynamics.com" },
            new() { FriendlyName = "QA", UniqueName = "unqqa", ApiUrl = "https://qa.crm.dynamics.com" },
        };

        var result = EnvironmentResolver.Resolve(environments, "qa");

        result.Should().NotBeNull();
        result!.ApiUrl.Should().Be("https://qa.crm.dynamics.com");
    }

    // #1834: two environments with the same display name are refused, listed by name and URL, with no IDs.
    [Fact]
    public void Resolve_TwoEnvironmentsWithSameFriendlyName_Throws()
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { Id = Guid.Parse("44444444-4444-4444-4444-444444444444"), FriendlyName = "Sales", UniqueName = "unqsales1", ApiUrl = "https://sales-one.crm.dynamics.com" },
            new() { Id = Guid.Parse("55555555-5555-5555-5555-555555555555"), FriendlyName = "Sales", UniqueName = "unqsales2", ApiUrl = "https://sales-two.crm.dynamics.com" },
        };

        var act = () => EnvironmentResolver.Resolve(environments, "Sales");

        var ex = act.Should().Throw<AmbiguousMatchException>().Which;
        ex.Message.Should().Contain("Multiple environments match 'Sales'")
            .And.Contain("Sales (https://sales-one.crm.dynamics.com)")
            .And.Contain("Sales (https://sales-two.crm.dynamics.com)")
            .And.NotContain("44444444").And.NotContain("55555555");
    }

    // One environment's display name equal to another's unique name names two environments: refused.
    [Fact]
    public void Resolve_NameOfOneEqualsUniqueNameOfAnother_Throws()
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { FriendlyName = "orgsales", UniqueName = "unqa", ApiUrl = "https://a.crm.dynamics.com" },
            new() { FriendlyName = "Sales", UniqueName = "orgsales", ApiUrl = "https://b.crm.dynamics.com" },
        };

        var act = () => EnvironmentResolver.Resolve(environments, "orgsales");

        act.Should().Throw<AmbiguousMatchException>();
    }

    [Fact]
    public void Resolve_PartialNameMatchingSeveral_ReturnsNull()
    {
        _environments.Add(new DiscoveredEnvironment
        {
            Id = Guid.NewGuid(),
            FriendlyName = "Staging Environment",
            UniqueName = "orgstaging",
            ApiUrl = "https://orgstaging.crm.dynamics.com"
        });

        var result = EnvironmentResolver.Resolve(_environments, "Environment");

        result.Should().BeNull();
    }

    [Fact]
    public void DescribeNoMatch_ListsNearMatchesByNameAndUrl_WithoutIds()
    {
        var environments = new List<DiscoveredEnvironment>
        {
            new() { Id = Guid.Parse("44444444-4444-4444-4444-444444444444"), FriendlyName = "Contoso Latest", UniqueName = "unqlatest", ApiUrl = "https://contoso-latest.crm.dynamics.com" },
            new() { FriendlyName = "Contoso Dev", UniqueName = "unqdev", ApiUrl = "https://contoso-dev.crm.dynamics.com" },
        };

        var message = EnvironmentResolver.DescribeNoMatch(environments, "test");

        message.Should().StartWith("Environment 'test' not found.")
            .And.Contain("Near matches (not selected)")
            .And.Contain("Contoso Latest (https://contoso-latest.crm.dynamics.com)")
            .And.NotContain("Contoso Dev")
            .And.NotContain("44444444");
    }

    [Fact]
    public void Resolve_SameEnvironmentListedTwice_ResolvesToIt()
    {
        var id = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var environments = new List<DiscoveredEnvironment>
        {
            new() { Id = id, FriendlyName = "Sales", UniqueName = "unqsales", ApiUrl = "https://sales.crm.dynamics.com" },
            new() { Id = id, FriendlyName = "Sales", UniqueName = "unqsales", ApiUrl = "https://sales.crm.dynamics.com" },
        };

        var result = EnvironmentResolver.Resolve(environments, "Sales");

        result.Should().NotBeNull();
        result!.ApiUrl.Should().Be("https://sales.crm.dynamics.com");
    }

    [Fact]
    public void DescribeNoMatch_EnvironmentWithNoNameOrUrl_IsNotABlankLine()
    {
        var environments = new List<DiscoveredEnvironment> { new() };

        var message = EnvironmentResolver.DescribeNoMatch(environments, "zzz");

        message.Should().Contain("  - (no name)");
        message.Split('\n').Should().NotContain(line => line.Trim() == "-");
    }

    [Fact]
    public void DescribeNoMatch_WithoutNearMatches_ListsAvailable()
    {
        var message = EnvironmentResolver.DescribeNoMatch(_environments, "zzz");

        message.Should().Contain("Available:")
            .And.Contain("Dev Environment (https://orgdev.crm.dynamics.com)")
            .And.Contain("Production (https://orgprod.crm.dynamics.com)");
    }

    [Fact]
    public void Resolve_NotFound_ReturnsNull()
    {
        var result = EnvironmentResolver.Resolve(_environments, "nonexistent");

        result.Should().BeNull();
    }

    [Fact]
    public void Resolve_EmptyList_ReturnsNull()
    {
        var result = EnvironmentResolver.Resolve(new List<DiscoveredEnvironment>(), "test");

        result.Should().BeNull();
    }

    [Fact]
    public void ResolveByUrl_WithValidUrl_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.ResolveByUrl(_environments, "https://orgtest.crm.dynamics.com");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Fact]
    public void ResolveByUrl_WithTrailingSlash_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.ResolveByUrl(_environments, "https://orgtest.crm.dynamics.com/");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Fact]
    public void ResolveByUrl_CaseInsensitive_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.ResolveByUrl(_environments, "HTTPS://ORGTEST.CRM.DYNAMICS.COM");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Fact]
    public void ResolveByUrl_HostOnly_ReturnsEnvironment()
    {
        var result = EnvironmentResolver.ResolveByUrl(_environments, "orgtest.crm.dynamics.com");

        result.Should().NotBeNull();
        result!.FriendlyName.Should().Be("Test Environment");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void ResolveByUrl_NullOrWhitespace_ReturnsNull(string? url)
    {
        var result = EnvironmentResolver.ResolveByUrl(_environments, url!);

        result.Should().BeNull();
    }

    [Fact]
    public void ResolveByUrl_NotFound_ReturnsNull()
    {
        var result = EnvironmentResolver.ResolveByUrl(_environments, "https://nonexistent.crm.dynamics.com");

        result.Should().BeNull();
    }

    [Fact]
    public void AmbiguousMatchException_Constructor_SetsMessage()
    {
        var exception = new AmbiguousMatchException("Test message");

        exception.Message.Should().Be("Test message");
    }

    [Fact]
    public void AmbiguousMatchException_IsException()
    {
        var exception = new AmbiguousMatchException("Test");

        exception.Should().BeAssignableTo<Exception>();
    }
}
