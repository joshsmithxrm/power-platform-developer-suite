using System.CommandLine;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Solutions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Solutions;

/// <summary>
/// The real command with no saved profile. Connecting fails there, so an exit code for the path means that the path was
/// checked before connecting, and so before an export that would be thrown away.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ExportOutputPathTests : IDisposable
{
    private readonly DirectoryInfo _config = Directory.CreateTempSubdirectory("ppds-export-path-");
    private readonly string? _originalConfigDir = Environment.GetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar);
    private readonly TextWriter _originalError = Console.Error;
    private readonly StringWriter _error = new();

    public ExportOutputPathTests()
    {
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _config.FullName);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        Console.SetError(_originalError);
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _originalConfigDir);
        _config.Delete(recursive: true);
    }

    [Fact]
    public async Task APathOutsideTheFolder_IsRefusedBeforeConnecting()
    {
        var exit = await RunAsync();

        Assert.Equal(ExitCodes.ValidationError, exit);
        Assert.Contains("resolves outside the current working directory", _error.ToString());
    }

    [Fact]
    public async Task APathOutsideTheFolder_ThatIsAllowed_GoesOnToConnect()
    {
        var exit = await RunAsync("--allow-outside-workspace");

        Assert.Equal(ExitCodes.AuthError, exit);
        Assert.DoesNotContain("resolves outside", _error.ToString());
    }

    private Task<int> RunAsync(params string[] more)
        => new RootCommand { ExportCommand.Create() }
            .Parse(["export", "demo", "--profile", "absent", "--output", Path.Combine(_config.FullName, "demo.zip"), .. more])
            .InvokeAsync();
}
