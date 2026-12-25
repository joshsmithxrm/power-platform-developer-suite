using System.CommandLine;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Auth;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Auth;

/// <summary>
/// A profile's name can be a number that is also the index of another profile. <c>--name</c> of <c>auth select</c> and
/// <c>auth delete</c> then means the name, because <c>--index</c> is there for the index.
/// </summary>
[Trait("Category", "Unit")]
[Collection(EnvironmentVariableMutatingCollection.Name)]
public sealed class AuthNumericProfileNameTests : IAsyncLifetime
{
    private readonly string? _originalConfigDir = Environment.GetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar);
    private readonly TextWriter _originalError = Console.Error;
    private readonly DirectoryInfo _configDir = Directory.CreateTempSubdirectory("ppds-numeric-name-");
    private readonly StringWriter _error = new();

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _configDir.FullName);
        var profiles = new ProfileCollection();
        // No application ID or user name: deleting one of these looks for no stored secret.
        foreach (var name in new[] { "Dev", "Customer", "2" })
            profiles.Add(new AuthProfile { Name = name, AuthMethod = AuthMethod.DeviceCode });
        using var store = new ProfileStore();
        await store.SaveAsync(profiles);
        Console.SetError(_error);
    }

    public Task DisposeAsync()
    {
        Console.SetError(_originalError);
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _originalConfigDir);
        _configDir.Delete(recursive: true);
        return Task.CompletedTask;
    }

    private static async Task<ProfileCollection> RunAsync(params string[] args)
    {
        Assert.Equal(ExitCodes.Success, await new RootCommand { AuthCommandGroup.Create() }.Parse(args).InvokeAsync());
        using var store = new ProfileStore();
        return await store.LoadAsync();
    }

    [Theory]
    [InlineData("--name", "2", 3)]
    [InlineData("--name", "1", 1)] // no profile has this name, so it still means the index
    [InlineData("--index", "2", 2)]
    public async Task Select_TakesTheNameFirst(string option, string value, int expected)
        => Assert.Equal(expected, (await RunAsync("auth", "select", option, value)).ActiveProfile?.Index);

    [Theory]
    [InlineData("--name", "2", 3)]
    [InlineData("--name", "1", 1)]
    [InlineData("--index", "2", 2)]
    public async Task Delete_TakesTheNameFirst(string option, string value, int expected)
        => Assert.Equal(new[] { 1, 2, 3 }.Except([expected]), (await RunAsync("auth", "delete", option, value)).All.Select(p => p.Index));
}
