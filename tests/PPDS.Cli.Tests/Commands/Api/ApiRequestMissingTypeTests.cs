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
    private const string Refusal = "Error: Mutating request blocked on Production environment '" + Url + "'. Add --confirm to proceed.";

    private sealed class WindowsOnlyTheoryAttribute : TheoryAttribute
    {
        public WindowsOnlyTheoryAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Needs the Windows credential store.";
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
    [InlineData(null, null, true)]
    [InlineData(EnvironmentType.Unknown, null, true)]
    [InlineData(EnvironmentType.Production, null, false)]
    [InlineData(EnvironmentType.Development, ProtectionLevel.Production, false)]
    [InlineData(EnvironmentType.Unknown, ProtectionLevel.Production, false)]
    public async Task ARefusedWrite_SaysWhenOnlyTheMissingTypeMakesItProduction(EnvironmentType? type, ProtectionLevel? protection, bool explained)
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

        var exit = await new RootCommand { ApiRequestCommand.Create() }
            .Parse(["request", "--path", "/api/data/v9.2/accounts", "--method", "POST", "--body", "{}"]).InvokeAsync();

        Assert.True(exit == ExitCodes.Failure, $"Exit code {exit}: {_error}");
        var expected = Refusal + (explained ? " This environment has no saved type, so it is treated as Production." : "");
        Assert.Contains(expected + Environment.NewLine, _error.ToString());

        // A caller refused for a missing confirmation is not shown how to lower the protection (#1829).
        Assert.DoesNotContain("env config", _error.ToString());
    }
}
