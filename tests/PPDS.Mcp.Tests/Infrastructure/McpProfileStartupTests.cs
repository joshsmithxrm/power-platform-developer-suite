using FluentAssertions;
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
        var pools = new Mock<IMcpConnectionPoolManager>(MockBehavior.Strict);
        var options = McpSessionOptions.Parse(new[] { "--profile", requested });
        using var context = await CreateContextAsync(pools.Object, options);

        var profile = () => context.GetActiveProfileAsync();
        var pool = () => context.GetPoolAsync();

        (await profile.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*Profile '{requested}' given with --profile was not found*");
        await pool.Should().ThrowAsync<InvalidOperationException>();
        pools.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Dev")]
    [InlineData("dev")]
    [InlineData("1")]
    [InlineData("[1]")]
    public async Task ExistingProfile_ByNameOrIndex_IsLocked(string requested)
    {
        var options = McpSessionOptions.Parse(new[] { "--profile", requested, "--read-only" });
        using var context = await CreateContextAsync(new Mock<IMcpConnectionPoolManager>().Object, options);

        (await context.GetActiveProfileAsync()).Name.Should().Be("Dev");
        context.IsReadOnly.Should().BeTrue();
    }

    private async Task<McpToolContext> CreateContextAsync(IMcpConnectionPoolManager pools, McpSessionOptions options)
    {
        var store = new ProfileStore(Path.Combine(_directory, "profiles.json"));
        var dev = new AuthProfile { Index = 1, Name = "Dev", Username = "dev@invalid.test", Environment = new() { Url = "https://dev.example.test" } };
        await store.SaveAsync(new ProfileCollection { Profiles = [dev], ActiveProfileIndex = 1 });
        var context = new McpToolContext(pools, store, new Mock<ISecureCredentialStore>().Object, options);
        await context.InitializeAsync();
        return context;
    }
}
