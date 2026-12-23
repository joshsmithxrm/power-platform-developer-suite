using System.CommandLine;
using PPDS.Auth;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Api;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Api;

/// <summary>
/// The real <c>api request</c> command. Its profile names a certificate file that does not exist: the file is opened only
/// for a sign-in, so a refusal shows that the command stopped before one. Windows only: a certificate profile reads the
/// credential store, which the Linux build machine does not have.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ApiRequestMissingTypeTests : IDisposable
{
    private const string Url = "https://a.invalid";

    private sealed class WindowsOnlyTheoryAttribute : TheoryAttribute
    {
        public WindowsOnlyTheoryAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Needs the Windows credential store.";
    }

    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Needs the Windows credential store.";
    }

    private readonly DirectoryInfo _config = Directory.CreateTempSubdirectory("ppds-api-type-");
    private readonly Dictionary<string, string?> _original = new();
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _error = new();

    public ApiRequestMissingTypeTests()
    {
        Set(ProfilePaths.ConfigDirEnvVar, _config.FullName);
        foreach (var name in new[] { EnvironmentVariableAuth.ClientIdVar, EnvironmentVariableAuth.ClientSecretVar,
            EnvironmentVariableAuth.TenantIdVar, EnvironmentVariableAuth.EnvironmentUrlVar, EnvironmentVariableAuth.CloudVar })
            Set(name, null);
        Console.SetError(_error);
    }

    private void Set(string name, string? value)
    {
        _original.Add(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        Console.SetError(_originalError);
        foreach (var (name, value) in _original)
            Environment.SetEnvironmentVariable(name, value);
        _config.Delete(recursive: true);
    }

    [WindowsOnlyTheory]
    [InlineData(EnvironmentType.Unknown, null)]
    [InlineData(EnvironmentType.Production, null)]
    [InlineData(EnvironmentType.Development, ProtectionLevel.Production)]
    [InlineData(EnvironmentType.Unknown, ProtectionLevel.Production)]
    public async Task ARefusedWrite_DoesNotBlameAMissingType_WhenOneIsSaved(EnvironmentType? type, ProtectionLevel? protection)
    {
        var exit = await PostAsync(type, protection);

        Assert.True(exit == ExitCodes.ConfirmationRequired, $"Exit code {exit}: {_error}");
        Assert.Contains($"--confirm-env {Url}", _error.ToString());
        Assert.DoesNotContain("This environment has no saved type, so it is treated as Production.", _error.ToString());

        // A caller refused for a missing confirmation is not shown how to lower the protection (#1829).
        Assert.DoesNotContain("env config", _error.ToString());
    }

    /// <summary>The type is read from Dataverse then, and this profile cannot connect (#2551).</summary>
    [WindowsOnlyFact]
    public async Task AWriteWithNoSavedType_ThatCannotConnect_IsAFailedConnection()
    {
        var exit = await PostAsync(type: null, protection: null);

        Assert.True(exit == ExitCodes.ConnectionError, $"Exit code {exit}: {_error}");
        Assert.Contains($"Could not connect to '{Url}'. Check the address", _error.ToString());
        Assert.DoesNotContain("--confirm-env", _error.ToString());
    }

    private async Task<int> PostAsync(EnvironmentType? type, ProtectionLevel? protection)
    {
        var profiles = new ProfileCollection();
        profiles.Add(new AuthProfile
        {
            Name = "p", Index = 1, AuthMethod = AuthMethod.CertificateFile,
            ApplicationId = "00000000-0000-0000-0000-000000000001", TenantId = "00000000-0000-0000-0000-000000000111",
            CertificatePath = Path.Combine(_config.FullName, "absent.pfx"), Environment = EnvironmentInfo.Create(Url, "a")
        }, setAsActive: true);
        using (var store = new ProfileStore())
            await store.SaveAsync(profiles);

        using (var store = new EnvironmentConfigStore(Path.Combine(_config.FullName, "environments.json")))
        {
            await store.UpdateAsync(collection =>
            {
                collection.Environments.Add(new EnvironmentConfig { Url = Url, Type = type, Protection = protection });
                return true;
            });
        }

        return await new RootCommand { ApiRequestCommand.Create() }
            .Parse(["request", "--path", "/api/data/v9.2/accounts", "--method", "POST", "--body", "{}"]).InvokeAsync();
    }

    [Theory]
    [InlineData("--path accounts", 3, "Validation.InvalidArguments")]
    [InlineData("--path /api/data/v9.2/accounts --body-file absent.json", 6, "Validation.FileNotFound")]
    [InlineData("--path /api/data/v9.2/accounts --profile nobody", 6, "Auth.ProfileNotFound")]
    public async Task AFailure_HasTheExitCodeOfItsError_AndIsJsonWhenAsked(string arguments, int expectedExit, string expectedCode)
    {
        var originalOut = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        int exit;
        try
        {
            exit = await new RootCommand { ApiRequestCommand.Create() }
                .Parse(["request", .. arguments.Split(' '), "--output-format", "json"]).InvokeAsync();
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.True(exit == expectedExit, $"Exit code {exit}: {output}{_error}");
        using var json = System.Text.Json.JsonDocument.Parse(output.ToString());
        Assert.Equal(expectedCode, json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}
