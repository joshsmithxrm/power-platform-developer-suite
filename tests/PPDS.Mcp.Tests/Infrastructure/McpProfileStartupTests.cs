using PPDS.Cli.Infrastructure.Errors;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Mcp.Infrastructure;
using Xunit;

namespace PPDS.Mcp.Tests.Infrastructure;

/// <summary>
/// What start-up does with a <c>--profile</c> value that passes the parser (#1718, round 4):
/// a name that matches no profile never yields a session that can reach Dataverse, and the
/// error names the requested profile.
/// </summary>
[Trait("Category", "Unit")]
public sealed class McpProfileStartupTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-mcp-profile-startup-" + Guid.NewGuid().ToString("N"));

    public McpProfileStartupTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a temporary folder left behind does not change any test's result.
        }
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("ro")]
    [InlineData("readonly")]
    [InlineData("2")]
    [InlineData("[2]")]
    public async Task UnknownProfile_NoToolCanReachDataverse_AndTheErrorNamesIt(string requested)
    {
        var providers = 0;
        var options = McpSessionOptions.Parse(new[] { "--profile", requested });
        using var context = await CreateContextAsync(options, () => providers++);

        var profile = () => context.GetActiveProfileAsync();
        var services = () => context.CreateServiceProviderAsync();

        (await profile.Should().ThrowAsync<PpdsException>())
            .WithMessage($"*Profile '{requested}' given with --profile was not found*");
        await services.Should().ThrowAsync<PpdsException>();
        providers.Should().Be(0);
    }

    [Theory]
    [InlineData("Dev")]
    [InlineData("dev")]
    [InlineData("1")]
    [InlineData("[1]")]
    public async Task ExistingProfile_ByNameOrIndex_IsLocked(string requested)
    {
        var options = McpSessionOptions.Parse(new[] { "--profile", requested, "--read-only" });
        using var context = await CreateContextAsync(options);

        (await context.GetActiveProfileAsync()).Name.Should().Be("Dev");
    }

    /// <summary>A profile's name can be a number that is also another profile's index. The session must not pick one silently.</summary>
    [Fact]
    public async Task ANameThatIsAnotherProfilesIndex_IsRefused_AndBracketsChoose()
    {
        AuthProfile[] others =
        [
            new() { Index = 2, Name = "Customer", Environment = new() { Url = "https://customer.example.test" } },
            new() { Index = 3, Name = "2", Environment = new() { Url = "https://two.example.test" } }
        ];

        using var ambiguous = await CreateContextAsync(McpSessionOptions.Parse(["--profile", "2"]), others: others);
        var profile = () => ambiguous.GetActiveProfileAsync();
        (await profile.Should().ThrowAsync<PpdsException>()).WithMessage("*'2'*ambiguous*[2] or [3]*")
            .Which.ErrorCode.Should().Be(ErrorCodes.Validation.InvalidArguments);

        using var byIndex = await CreateContextAsync(McpSessionOptions.Parse(["--profile", "[3]"]), others: others);
        (await byIndex.GetActiveProfileAsync()).Name.Should().Be("2");
    }

    private async Task<McpToolContext> CreateContextAsync(
        McpSessionOptions options, Action? onProviderCreated = null, params AuthProfile[] others)
    {
        var store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        var dev = new AuthProfile { Index = 1, Name = "Dev", Username = "dev@invalid.test", Environment = new() { Url = "https://dev.example.test" } };
        await store.SaveAsync(new ProfileCollection { Profiles = [dev, .. others], ActiveProfileIndex = 1 });
        var context = new McpToolContext(store, new Mock<ISecureCredentialStore>().Object, options)
        {
            ServiceProviderFactory = (_, _) =>
            {
                onProviderCreated?.Invoke();
                return new ServiceCollection().BuildServiceProvider();
            }
        };
        await context.InitializeAsync();
        return context;
    }
}
