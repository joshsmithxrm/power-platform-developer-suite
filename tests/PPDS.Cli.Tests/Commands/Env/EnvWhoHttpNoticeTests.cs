using FluentAssertions;
using PPDS.Auth;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Env;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Env;

/// <summary><c>ppds env who</c> says that it uses https when the profile's environment was saved with an http address.</summary>
/// <remarks>Runs the real command. The certificate file doesn't exist, so it ends before anything is sent.</remarks>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class EnvWhoHttpNoticeTests : IDisposable
{
    private readonly string? _originalConfigDir = Environment.GetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar);
    private readonly TextWriter _originalError = Console.Error;
    private readonly TextWriter _originalOut = Console.Out;
    private readonly string _configDir = Path.Combine(Path.GetTempPath(), "ppds-envwho-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly StringWriter _error = new();
    private readonly StringWriter _out = new();

    public EnvWhoHttpNoticeTests()
    {
        Directory.CreateDirectory(_configDir);
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _configDir);
        EnvironmentAddress.ResetAnnounced();
        Console.SetError(_error);
        Console.SetOut(_out);
    }

    public void Dispose()
    {
        Console.SetError(_originalError);
        Console.SetOut(_originalOut);
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _originalConfigDir);
        EnvironmentAddress.ResetAnnounced();
        _error.Dispose();
        _out.Dispose();
        try { Directory.Delete(_configDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task ASavedHttpAddress_IsAnnouncedOnceOnStderr_AlsoWithJsonOutput()
    {
        await File.WriteAllTextAsync(Path.Combine(_configDir, "profiles.json"), """
            {"version":2,"activeProfile":"sp","profiles":[{"index":1,"name":"sp","authMethod":"CertificateFile","cloud":"Public",
              "applicationId":"22222222-2222-2222-2222-222222222222","tenantId":"11111111-1111-1111-1111-111111111111","certificatePath":"missing.pfx",
              "environment":{"url":"http://notice.example.test","displayName":"Test"}}]}
            """);

        var root = new System.CommandLine.RootCommand { EnvCommandGroup.Create() };
        var exit = await root.Parse(["env", "who", "--output-format", "Json"]).InvokeAsync();

        exit.Should().NotBe(ExitCodes.Success);
        const string notice = "PPDS uses https://notice.example.test instead";
        (_error.ToString().Split(notice).Length - 1).Should().Be(1);
        _out.ToString().Should().NotContain(notice);
    }
}
