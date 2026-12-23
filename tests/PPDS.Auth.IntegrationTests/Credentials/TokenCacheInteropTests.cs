using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Tests.Shared;
using Xunit;

namespace PPDS.Auth.IntegrationTests.Credentials;

/// <summary>
/// The token cache in the store of the operating system: a DPAPI file on Windows, the Keychain on macOS and the keyring
/// on Linux. No account is used: a sign-in stops where the browser or the device code would start.
/// </summary>
/// <remarks>
/// The Keychain and the keyring hold one entry per user, wherever the configuration folder is. These tests replace and
/// remove it, so on macOS and Linux they run only on a GitHub runner.
/// </remarks>
[Collection(OperatingSystemStoreCollection.Name)]
[Trait("Category", "Integration")]
public sealed class TokenCacheInteropTests : IDisposable
{
    private const string EnvironmentUrl = "https://org.example.test";
    private static readonly byte[] EmptyCache = Encoding.UTF8.GetBytes("{}");

    private readonly string? _previousConfigDir = Environment.GetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar);
    private readonly DirectoryInfo _configDir = Directory.CreateTempSubdirectory("ppds-token-cache-");

    public TokenCacheInteropTests()
        => Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _configDir.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ProfilePaths.ConfigDirEnvVar, _previousConfigDir);
        _configDir.Delete(recursive: true);
    }

    [SkippableTheory]
    [InlineData("browser")]
    [InlineData("device code")]
    public async Task FirstSignIn_GetsAsFarAsThePrompt(string flow)
    {
        SkipUnlessTheStoreMayBeChanged();
        using ICredentialProvider provider = flow == "browser"
            ? new InteractiveBrowserCredentialProvider()
            : new DeviceCodeCredentialProvider();

        var error = await Record.ExceptionAsync(() => provider.CreateServiceClientAsync(EnvironmentUrl));

        var prompts = new List<string>();
        while (InteractiveSignInTripwireAttribute.BlockedAttempts.TryDequeue(out var prompt))
            prompts.Add(prompt);
        error.Should().BeOfType<AuthenticationException>(because: "only the test's own block stops the sign-in: {0}", error)
            .Which.ErrorCode.Should().Be("Auth.InteractiveSignInBlocked");
        prompts.Should().ContainSingle();
    }

    [SkippableFact]
    public async Task Clear_RemovesTheTokensFromTheStoreThatHoldsThem()
    {
        SkipUnlessTheStoreMayBeChanged();
        var client = MsalClientBuilder.CreateClient(CloudEnvironment.Public, tenantId: null);
        var cache = await MsalClientBuilder.CreateAndRegisterCacheAsync(client);
        cache.Should().NotBeNull();
        cache!.SaveUnencryptedTokenCache(EmptyCache);
        cache.LoadUnencryptedTokenCache().Should().Equal(EmptyCache);
        File.Exists(ProfilePaths.TokenCacheFile).Should().BeTrue();
        if (!OperatingSystem.IsWindows())
            new FileInfo(ProfilePaths.TokenCacheFile).Length.Should().Be(0, "the tokens belong in the keyring, not in the file");

        await TokenCacheManager.ClearAllCachesAsync();

        cache.LoadUnencryptedTokenCache().Should().BeEmpty();
        File.Exists(ProfilePaths.TokenCacheFile).Should().BeFalse();
        await TokenCacheManager.ClearAllCachesAsync(); // with nothing left
    }

    private static void SkipUnlessTheStoreMayBeChanged()
    {
        if (OperatingSystem.IsWindows())
            return; // a file in the test's own configuration folder

        Skip.IfNot(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted", "It would remove the user's own sign-ins.");
        Skip.If(OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("PPDS_TEST_LIBSECRET") != "1", "No keyring.");
    }
}

/// <summary>Tests that use the store of the operating system run one after the other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class OperatingSystemStoreCollection
{
    public const string Name = "Store of the operating system";
}
