using System.CommandLine;
using System.Text.Json;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Connections;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Connections;

/// <summary>
/// #2634: an application cannot list connections. The commands said so in neither case: for the environment's address they
/// reported a missing ID, for its name an unsupported sign-in with a suggestion that does not help.
/// Runs the real commands. They fail before anything is sent.
/// </summary>
[Collection(EnvironmentVariableMutatingCollection.Name)]
[Trait("Category", "Unit")]
public sealed class SignInLimitTests : IDisposable
{
    private const string Address = "https://sample.invalid";

    private static readonly string[] Variables =
        ["PPDS_CONFIG_DIR", "PPDS_CLIENT_ID", "PPDS_CLIENT_SECRET", "PPDS_TENANT_ID", "PPDS_ENVIRONMENT_URL"];

    private readonly Dictionary<string, string?> _previous = Variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ppds-connections-");
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    public SignInLimitTests()
    {
        foreach (var name in Variables) Environment.SetEnvironmentVariable(name, null);
        Environment.SetEnvironmentVariable("PPDS_CONFIG_DIR", _folder.FullName);
        Console.SetOut(_out);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        _folder.Delete(recursive: true);
    }

    [Theory]
    [InlineData("list", Address, ErrorCodes.Validation.RequiredField, ExitCodes.InvalidArguments)]
    [InlineData("list", "Sample", ErrorCodes.Operation.NotSupported, ExitCodes.Failure)]
    [InlineData("get sample", Address, ErrorCodes.Validation.RequiredField, ExitCodes.InvalidArguments)]
    [InlineData("get sample", "Sample", ErrorCodes.Operation.NotSupported, ExitCodes.Failure)]
    public async Task AnApplication_IsToldItsLimit_ByAddressAndByName(string command, string environment, string code, int exitCode)
    {
        var (exit, error) = await RunAsync(AuthMethod.CertificateFile, $"{command} --environment {environment}");

        // The codes are those of 2.0. Only the message is new.
        Assert.Equal(exitCode, exit);
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(
            "This profile signs in as an application. That sign-in cannot look up the environment or list its connections. " +
            "Use a profile that signs in with a browser or a device code: create one with 'ppds auth create --name <profile>', " +
            "then add '--profile <profile> --environment <environment name>'.",
            error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task AUserWithAPassword_IsNotCalledAnApplication()
    {
        var (_, error) = await RunAsync(AuthMethod.UsernamePassword, $"list --environment {Address}");

        var message = error.GetProperty("message").GetString();
        Assert.Contains("a user name and password", message);
        Assert.DoesNotContain("application", message);
    }

    /// <summary>A browser sign-in can look the environment up, but only by its name.</summary>
    [Fact]
    public async Task AUserWithABrowser_IsToldToNameTheEnvironment()
    {
        var (exit, error) = await RunAsync(AuthMethod.InteractiveBrowser, $"list --environment {Address}");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("'--environment <environment name>'", error.GetProperty("message").GetString());
    }

    private async Task<(int Exit, JsonElement Error)> RunAsync(AuthMethod method, string line)
    {
        using (var store = new ProfileStore(Path.Combine(_folder.FullName, "profiles.json")))
        {
            var profiles = new ProfileCollection();
            profiles.Add(new AuthProfile
            {
                Name = "sample", AuthMethod = method, TenantId = Guid.NewGuid().ToString(), ApplicationId = Guid.NewGuid().ToString(),
                CertificatePath = Path.Combine(_folder.FullName, "absent.pfx"), Username = "user@sample.invalid"
            });
            await store.SaveAsync(profiles);
        }

        var exit = await ConnectionsCommandGroup.Create().Parse($"{line} --output-format Json").InvokeAsync();
        var text = _out.ToString() + _error;
        using var json = JsonDocument.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)]);
        return (exit, json.RootElement.GetProperty("error").Clone());
    }
}
