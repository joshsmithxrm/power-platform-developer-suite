using System.CommandLine;
using PPDS.Auth;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Env;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Env;

/// <summary>
/// <c>ppds env who</c> uses the four sign-in variables as every connecting command does. The runs end at an
/// <c>--environment</c> that conflicts with the variables, or at a missing variable, so none reaches a network.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class EnvWhoSignInVariablesTests : IDisposable
{
    private const string Ci = "https://ci.invalid";
    private const string Secret = "synthetic-secret";

    private readonly DirectoryInfo _configDir = Directory.CreateTempSubdirectory("ppds-envwho-variables-");
    private readonly Dictionary<string, string?> _original = new();
    private readonly TextWriter _originalError = Console.Error;
    private readonly TextWriter _originalOut = Console.Out;
    private readonly StringWriter _output = new();

    public EnvWhoSignInVariablesTests()
    {
        Set(ProfilePaths.ConfigDirEnvVar, _configDir.FullName);
        Set(EnvironmentVariableAuth.ClientIdVar, "00000000-0000-0000-0000-000000000001");
        Set(EnvironmentVariableAuth.ClientSecretVar, Secret);
        Set(EnvironmentVariableAuth.TenantIdVar, "00000000-0000-0000-0000-000000000111");
        Set(EnvironmentVariableAuth.EnvironmentUrlVar, Ci);
        Set(EnvironmentVariableAuth.CloudVar, null);
        Console.SetError(_output);
        Console.SetOut(_output);
    }

    private void Set(string name, string? value)
    {
        _original.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        Console.SetError(_originalError);
        Console.SetOut(_originalOut);
        foreach (var (name, value) in _original)
            Environment.SetEnvironmentVariable(name, value);
        _configDir.Delete(recursive: true);
    }

    private async Task<int> RunAsync(params string[] args)
    {
        var exit = await new RootCommand { EnvCommandGroup.Create() }.Parse(["env", "who", .. args]).InvokeAsync();
        Assert.DoesNotContain(Secret, _output.ToString());
        return exit;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheVariablesWinOverASavedProfile_AndNeedNone(bool savedProfile)
    {
        if (savedProfile)
        {
            var profiles = new ProfileCollection();
            profiles.Add(new AuthProfile
            {
                Name = "Dev", AuthMethod = AuthMethod.DeviceCode, Environment = EnvironmentInfo.Create("https://dev.invalid", "Dev")
            }, setAsActive: true);
            using var store = new ProfileStore();
            await store.SaveAsync(profiles);
        }

        var exit = await RunAsync("--environment", "https://other.invalid");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains($"Connected to... {Ci}", _output.ToString());
        Assert.Contains($"PPDS_ENVIRONMENT_URL '{Ci}' conflicts with --environment 'https://other.invalid'", _output.ToString());
    }

    [Fact]
    public async Task IncompleteVariables_AreReported()
    {
        Set(EnvironmentVariableAuth.TenantIdVar, null);

        Assert.Equal(ExitCodes.AuthError, await RunAsync());

        Assert.Contains($"Missing: {EnvironmentVariableAuth.TenantIdVar}", _output.ToString());
    }
}
