using System.CommandLine;
using System.Text.Json;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Auth;
using PPDS.Cli.Commands.Env;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

/// <summary>
/// <c>auth who</c> and <c>env who</c> report on the profile named with <c>--profile</c>. They could only report on the
/// active profile. Runs the real commands on a temporary configuration folder; no case reaches a network.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class WhoProfileOptionTests : IAsyncLifetime
{
    private readonly string? _originalConfigDir = Environment.GetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar);
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "ppds-who-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_configDir);
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _configDir);
        var profiles = new ProfileCollection();
        profiles.Add(new AuthProfile { Name = "first", AuthMethod = AuthMethod.DeviceCode }, setAsActive: true);
        profiles.Add(new AuthProfile { Name = "second", AuthMethod = AuthMethod.DeviceCode });
        using var store = new ProfileStore();
        await store.SaveAsync(profiles);
        Console.SetOut(_out);
        Console.SetError(_error);
    }

    public Task DisposeAsync()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _originalConfigDir);
        try { Directory.Delete(_configDir, recursive: true); } catch { /* best effort */ }
        return Task.CompletedTask;
    }

    private static Task<int> InvokeAsync(params string[] args)
        => new RootCommand { AuthCommandGroup.Create(), EnvCommandGroup.Create() }.Parse(args).InvokeAsync();

    [Theory]
    [InlineData("second", "second")]
    [InlineData("2", "second")]
    [InlineData(null, "first")]
    public async Task AuthWho_ReportsTheNamedProfile_OrTheActiveOne(string? selector, string expected)
    {
        string[] args = ["auth", "who", "--output-format", "Json"];
        var exit = await InvokeAsync(selector is null ? args : [.. args, "--profile", selector]);

        Assert.Equal(ExitCodes.Success, exit);
        using var json = JsonDocument.Parse(_out.ToString());
        Assert.Equal(expected, json.RootElement.GetProperty("data").GetProperty("active").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("second", "[2] second")]
    [InlineData(null, "[1] first")]
    public async Task EnvWho_UsesTheNamedProfile_OrTheActiveOne(string? selector, string expected)
    {
        // Neither profile has an environment, so the command names the profile it chose and stops before connecting.
        string[] args = ["env", "who"];
        await InvokeAsync(selector is null ? args : [.. args, "--profile", selector]);

        Assert.Contains($"Profile: {expected}", _error.ToString());
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("env")]
    public async Task Who_RefusesAProfileThatDoesNotExist(string group)
    {
        var exit = await InvokeAsync(group, "who", "--profile", "missing");

        Assert.NotEqual(ExitCodes.Success, exit);
        Assert.Contains("Profile 'missing' not found.", _error.ToString());
    }
}
