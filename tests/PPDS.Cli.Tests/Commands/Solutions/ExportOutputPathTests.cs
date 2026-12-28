using System.CommandLine;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Solutions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Solutions;

/// <summary>
/// The real command with no saved profile. Connecting fails there, so an exit code for the path means that the path was
/// checked before connecting, and so before an export that would be thrown away. The path is relative because other tests
/// change the current folder.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class ExportOutputPathTests : IDisposable
{
    private static readonly string OutsidePath = Path.Combine("..", "demo.zip");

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
        var exit = await RunAsync(OutsidePath);

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("resolves outside the current working directory", _error.ToString());
    }

    [Fact]
    public async Task APathOutsideTheFolder_ThatIsAllowed_GoesOnToConnect()
    {
        var exit = await RunAsync(OutsidePath, "--allow-outside-workspace");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.DoesNotContain("resolves outside", _error.ToString());
    }

    [Fact]
    public async Task AFolderThatDoesNotExist_IsRefusedBeforeConnecting()
    {
        var exit = await RunAsync(Path.Combine($"absent-{Guid.NewGuid():N}", "demo.zip"));

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Contains("does not exist", _error.ToString());
    }

    private static Task<int> RunAsync(string output, params string[] more)
        => new RootCommand { ExportCommand.Create() }
            .Parse(["export", "demo", "--profile", "absent", "--output", output, .. more])
            .InvokeAsync();
}
