using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Auth;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Profile;
using Xunit;

namespace PPDS.Cli.Tests.Services.Profile;

/// <summary>
/// <c>ppds auth clear</c>, from the service to its messages and exit code. Every store is a fake or lies in the test's folder.
/// </summary>
public sealed class ClearAllTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ppds-clear-");
    private readonly ProfileStore _store;
    private readonly Mock<ISecureCredentialStore> _credentials = new();
    private readonly List<string?> _clearedTokenCaches = [];
    private Exception? _tokenCacheError;

    public ClearAllTests() => _store = new ProfileStore(Path.Combine(_dir.FullName, "profiles.json"));

    private string TokenCachePath => Path.Combine(_dir.FullName, ProfilePaths.TokenCacheFileName);

    public void Dispose()
    {
        _store.Dispose();
        _dir.Delete(recursive: true);
    }

    [Fact]
    public async Task WithProfiles_ClearsEverything_AndKeepsTheKnownMessages()
    {
        await SaveAProfileAsync();

        var (exitCode, status) = await ClearAsync();

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(["Authentication profiles and token cache removed", "Stored credentials removed"], status);
        AssertBothStoresWereCleared();
        Assert.Equal(0, (await _store.LoadAsync()).Count);
    }

    [Fact]
    public async Task WithoutProfiles_StillClearsTokensAndCredentials()
    {
        var (exitCode, status) = await ClearAsync();

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(["No profiles to clear.", "No saved sign-in tokens or stored credentials are left."], status);
        AssertBothStoresWereCleared();
    }

    [Fact]
    public async Task WhenTheTokensCannotBeRemoved_SaysSo_AndStillClearsTheCredentials()
    {
        await SaveAProfileAsync();
        _tokenCacheError = new AuthenticationException("The keyring could not be cleared.");

        var (exitCode, status) = await ClearAsync();

        Assert.Equal(ExitCodes.AuthError, exitCode);
        Assert.Equal(["Authentication profiles removed", "Stored credentials removed", "Error: The keyring could not be cleared."], status);
        AssertBothStoresWereCleared();
    }

    [Fact]
    public async Task WhenTheCredentialsCannotBeRemoved_SaysSo()
    {
        await SaveAProfileAsync();
        FailToClearTheCredentials();

        var (exitCode, status) = await ClearAsync();

        Assert.Equal(ExitCodes.AuthError, exitCode);
        Assert.Equal(["Authentication profiles and token cache removed", "Error: The credential store is locked."], status);
    }

    /// <summary>In a container without a usable keyring the command succeeded when there was nothing to clear.</summary>
    [Fact]
    public async Task WithNoSignOfASavedSignIn_AnUnusableStoreIsAWarning()
    {
        FailToClearTheCredentials();

        var (exitCode, status) = await ClearAsync();

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(["No profiles to clear.", "Warning: The credential store is locked."], status);
    }

    [Fact]
    public async Task WithoutProfiles_ButWithATokenCache_AnUnusableStoreIsAnError()
    {
        await File.WriteAllTextAsync(TokenCachePath, "");
        _tokenCacheError = new AuthenticationException("The keyring could not be cleared.");

        var (exitCode, status) = await ClearAsync();

        Assert.Equal(ExitCodes.AuthError, exitCode);
        Assert.Equal(["No profiles to clear.", "Error: The keyring could not be cleared."], status);
    }

    private async Task SaveAProfileAsync()
    {
        var collection = new ProfileCollection();
        collection.Add(new AuthProfile { Name = "dev" });
        await _store.SaveAsync(collection);
    }

    private void FailToClearTheCredentials()
        => _credentials.Setup(c => c.ClearAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AuthenticationException("The credential store is locked."));

    private async Task<(int ExitCode, string[] Status)> ClearAsync()
    {
        var service = new ProfileService(_store, NullLogger<ProfileService>.Instance, () => _credentials.Object,
            clearTokenCache: path =>
            {
                _clearedTokenCaches.Add(path);
                return _tokenCacheError == null ? Task.CompletedTask : Task.FromException(_tokenCacheError);
            });
        using var status = new StringWriter();
        var exitCode = AuthCommandGroup.ReportClear(await service.ClearAllAsync(), status);
        return (exitCode, status.ToString().Split(System.Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private void AssertBothStoresWereCleared()
    {
        Assert.Equal([TokenCachePath], _clearedTokenCaches);
        _credentials.Verify(c => c.ClearAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
