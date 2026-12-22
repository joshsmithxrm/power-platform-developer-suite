using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Auth.Cloud;
using PPDS.Auth.Credentials;
using PPDS.Auth.Profiles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Services;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Commands.Serve;

/// <summary>
/// Tests for DaemonConnectionPoolManager.
/// Note: Pool creation tests require live ProfileStore/credentials and are in integration tests.
/// These tests focus on interface contract and disposal behavior.
/// </summary>
public class DaemonConnectionPoolManagerTests
{
    #region Construction Tests

    [Fact]
    public void Constructor_CreatesInstance_WithDefaultLogger()
    {
        // Act
        var manager = new DaemonConnectionPoolManager();

        // Assert
        manager.Should().NotBeNull();
    }

    [Fact]
    public void Constructor_AcceptsCustomProfileLoader()
    {
        // Arrange
        Func<CancellationToken, Task<ProfileCollection>> customLoader =
            ct => Task.FromResult(new ProfileCollection());

        // Act
        var manager = new DaemonConnectionPoolManager(loadProfilesAsync: customLoader);

        // Assert
        manager.Should().NotBeNull();
    }

    [Fact]
    public void Constructor_AcceptsCustomTimeout()
    {
        // Arrange
        var customTimeout = TimeSpan.FromSeconds(30);

        // Act
        var manager = new DaemonConnectionPoolManager(poolCreationTimeout: customTimeout);

        // Assert
        manager.Should().NotBeNull();
    }

    [Fact]
    public async Task OriginalConstructor_PreservesNoInteractivePolicy()
    {
        await using var manager = new DaemonConnectionPoolManager(null, null, null);
        using var source = manager.CreateConnectionSource(CreateProfileWithEnvId(), "https://org.crm.dynamics.com",
            null, new Mock<ISecureCredentialStore>().Object);

        // Construction-only contract: inspect the callback without acquiring a token or opening a browser.
        var field = typeof(PPDS.Auth.Pooling.ProfileConnectionSource).GetField("_beforeInteractiveAuth",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.GetValue(source).Should().BeNull();
        typeof(DaemonConnectionPoolManager).GetConstructor([
            typeof(Microsoft.Extensions.Logging.ILoggerFactory),
            typeof(Func<CancellationToken, Task<ProfileCollection>>), typeof(TimeSpan?)
        ]).Should().NotBeNull("the existing public constructor must remain binary compatible");
    }

    [Fact]
    public async Task ExplicitInteractivePolicy_IsForwardedToConnectionSource()
    {
        Action<DeviceCodeInfo> challenge = _ => throw new InvalidOperationException("Must not start a login");
        Action<DeviceCodeInfo>? received = null;
        Func<Action<DeviceCodeInfo>?, PreAuthDialogResult> policy = callback =>
        {
            received = callback;
            return PreAuthDialogResult.Cancel;
        };
        await using var manager = new DaemonConnectionPoolManager(null, null, null, policy);
        using var source = manager.CreateConnectionSource(CreateProfileWithEnvId(), "https://org.crm.dynamics.com",
            challenge, new Mock<ISecureCredentialStore>().Object);
        var field = typeof(PPDS.Auth.Pooling.ProfileConnectionSource).GetField("_beforeInteractiveAuth",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var forwarded = (Func<Action<DeviceCodeInfo>?, PreAuthDialogResult>)field.GetValue(source)!;

        forwarded.Should().BeSameAs(policy);
        forwarded(challenge).Should().Be(PreAuthDialogResult.Cancel);
        received.Should().BeSameAs(challenge);
    }

    [Fact]
    public async Task ServiceProvider_StillResolvesDefaultConstructorWithoutInteractivePolicy()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCliApplicationServices();
        services.AddSingleton<DaemonConnectionPoolManager>();
        await using var provider = services.BuildServiceProvider();

        var manager = provider.GetRequiredService<DaemonConnectionPoolManager>();
        using var source = manager.CreateConnectionSource(CreateProfileWithEnvId(), "https://org.crm.dynamics.com",
            null, new Mock<ISecureCredentialStore>().Object);
        var field = typeof(PPDS.Auth.Pooling.ProfileConnectionSource).GetField("_beforeInteractiveAuth",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.GetValue(source).Should().BeNull();
    }

    #endregion

    #region InvalidateProfile Tests

    [Fact]
    public void InvalidateProfile_DoesNotThrow_WhenNoPoolsExist()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act - Should not throw even when no pools exist
        var act = () => manager.InvalidateProfile("nonexistent");

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void InvalidateProfile_DoesNotThrow_WhenProfileNameIsEmpty()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act - Should handle empty/null gracefully
        var act = () => manager.InvalidateProfile("");

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void InvalidateProfile_DoesNotThrow_WhenProfileNameIsNull()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act
        var act = () => manager.InvalidateProfile(null!);

        // Assert
        act.Should().NotThrow();
    }

    #endregion

    #region InvalidateEnvironment Tests

    [Fact]
    public void InvalidateEnvironment_DoesNotThrow_WhenNoPoolsExist()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act
        var act = () => manager.InvalidateEnvironment("https://nonexistent.crm.dynamics.com");

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void InvalidateEnvironment_DoesNotThrow_WhenUrlIsEmpty()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act
        var act = () => manager.InvalidateEnvironment("");

        // Assert
        act.Should().NotThrow();
    }

    #endregion

    #region Disposal Tests

    [Fact]
    public async Task DisposeAsync_CanBeCalledMultipleTimes()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act - Should not throw on multiple disposals
        await manager.DisposeAsync();
        var act = async () => await manager.DisposeAsync();

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task GetOrCreatePoolAsync_ThrowsObjectDisposedException_AfterDisposal()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();
        await manager.DisposeAsync();

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            new[] { "test" },
            "https://test.crm.dynamics.com");

        // Assert
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    #endregion

    #region Argument Validation Tests

    [Fact]
    public async Task GetOrCreatePoolAsync_ThrowsArgumentException_WhenProfileNamesEmpty()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            Array.Empty<string>(),
            "https://test.crm.dynamics.com");

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*At least one profile name*");
    }

    [Fact]
    public async Task GetOrCreatePoolAsync_ThrowsArgumentException_WhenProfileNamesNull()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            null!,
            "https://test.crm.dynamics.com");

        // Assert
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetOrCreatePoolAsync_ThrowsArgumentException_WhenEnvironmentUrlInvalid(string? url)
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            new[] { "test" },
            url!);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Environment URL*");
    }

    #endregion

    #region Profile Loader Injection Tests

    [Fact]
    public async Task GetOrCreatePoolAsync_UsesInjectedProfileLoader()
    {
        // Arrange
        var loaderCalled = false;
        Func<CancellationToken, Task<ProfileCollection>> customLoader = ct =>
        {
            loaderCalled = true;
            // Return empty collection - will fail to find profile, but proves loader was called
            return Task.FromResult(new ProfileCollection());
        };

        var manager = new DaemonConnectionPoolManager(loadProfilesAsync: customLoader);

        // Act - Will throw because profile not found, but loader should be called
        try
        {
            await manager.GetOrCreatePoolAsync(
                new[] { "nonexistent" },
                "https://test.crm.dynamics.com");
        }
        catch (PpdsException)
        {
            // Expected - profile not found
        }

        // Assert
        loaderCalled.Should().BeTrue("the injected profile loader should be called");
    }

    [Fact]
    public async Task GetOrCreatePoolAsync_ProfileNotFound_SaysSo()
    {
        // Arrange
        Func<CancellationToken, Task<ProfileCollection>> customLoader =
            ct => Task.FromResult(new ProfileCollection());

        var manager = new DaemonConnectionPoolManager(loadProfilesAsync: customLoader);

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            new[] { "nonexistent" },
            "https://test.crm.dynamics.com");

        // Assert
        await act.Should().ThrowAsync<PpdsException>()
            .WithMessage("*Profile 'nonexistent' not found*")
            .Where(ex => ex.ErrorCode == ErrorCodes.Profile.NotFound);
    }

    #endregion

    #region Timeout Tests

    [Fact]
    public async Task GetOrCreatePoolAsync_TimesOut_ThrowsTimeoutException()
    {
        // Arrange - loader that never completes
        Func<CancellationToken, Task<ProfileCollection>> slowLoader = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ProfileCollection();
        };

        var manager = new DaemonConnectionPoolManager(
            loadProfilesAsync: slowLoader,
            poolCreationTimeout: TimeSpan.FromMilliseconds(100));

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            new[] { "test" },
            "https://test.crm.dynamics.com");

        // Assert
        await act.Should().ThrowAsync<TimeoutException>()
            .WithMessage("*timed out*");
    }

    [Fact]
    public async Task GetOrCreatePoolAsync_CallerCancellation_ThrowsOperationCanceledException()
    {
        // Arrange - loader that waits for cancellation
        Func<CancellationToken, Task<ProfileCollection>> slowLoader = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ProfileCollection();
        };

        var manager = new DaemonConnectionPoolManager(
            loadProfilesAsync: slowLoader,
            poolCreationTimeout: TimeSpan.FromMinutes(5)); // Long timeout

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(50)); // Cancel quickly

        // Act
        var act = async () => await manager.GetOrCreatePoolAsync(
            new[] { "test" },
            "https://test.crm.dynamics.com",
            cancellationToken: cts.Token);

        // Assert - Should throw OperationCanceledException, not TimeoutException
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetOrCreatePoolAsync_TimeoutRemovesFailedEntry_NextCallCanRetry()
    {
        // Arrange
        var callCount = 0;
        Func<CancellationToken, Task<ProfileCollection>> slowThenFastLoader = async ct =>
        {
            callCount++;
            if (callCount == 1)
            {
                // First call - slow, will timeout
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            // Subsequent calls - return immediately (but still empty, so will fail on profile lookup)
            return new ProfileCollection();
        };

        var manager = new DaemonConnectionPoolManager(
            loadProfilesAsync: slowThenFastLoader,
            poolCreationTimeout: TimeSpan.FromMilliseconds(100));

        // Act - First call times out
        try
        {
            await manager.GetOrCreatePoolAsync(
                new[] { "test" },
                "https://test.crm.dynamics.com");
        }
        catch (TimeoutException)
        {
            // Expected
        }

        // Act - Second call should retry (not use cached failed entry)
        try
        {
            await manager.GetOrCreatePoolAsync(
                new[] { "test" },
                "https://test.crm.dynamics.com");
        }
        catch (PpdsException)
        {
            // Expected - profile not found, but proves loader was called again
        }

        // Assert - Loader should have been called twice
        callCount.Should().Be(2, "timeout should have removed failed entry, allowing retry");
    }

    #endregion

    #region DI Registration Tests (H4 — IConnectionService)

    // Helper: creates a minimal mock IConnectionSource for CreateProviderFromSources tests
    private static Mock<IConnectionSource> CreateMockSource()
    {
        var mockSource = new Mock<IConnectionSource>();
        mockSource.Setup(s => s.Name).Returns("test-source");
        mockSource.Setup(s => s.MaxPoolSize).Returns(1);
        return mockSource;
    }

    // Helper: creates an AuthProfile with an environment selected via Global Discovery
    private static AuthProfile CreateProfileWithEnvId(string? environmentId = "env-00000000-0000-0000-0000-000000000001")
        => new()
        {
            AuthMethod = AuthMethod.DeviceCode,
            Cloud = CloudEnvironment.Public,
            TenantId = "tenant-id",
            Environment = environmentId is null ? null : new PPDS.Auth.Profiles.EnvironmentInfo
            {
                Url = "https://org.crm.dynamics.com",
                DisplayName = "Test Org",
                EnvironmentId = environmentId
            }
        };

    [Fact]
    public void CreateProviderFromSources_WithEnvironmentId_ResolvesIConnectionService()
    {
        // Arrange
        var manager = new DaemonConnectionPoolManager();
        var mockSource = CreateMockSource();
        var mockCredentialStore = new Mock<ISecureCredentialStore>();
        var profile = CreateProfileWithEnvId("env-00000000-0000-0000-0000-000000000001");

        // Act
        using var provider = manager.CreateProviderFromSources(
            new[] { mockSource.Object },
            mockCredentialStore.Object,
            profile,
            "https://org.crm.dynamics.com");

        // Assert — IConnectionService must resolve without throwing (shakedown H4)
        var act = () => provider.GetRequiredService<IConnectionService>();
        act.Should().NotThrow("the daemon DI container must resolve IConnectionService when environment ID is known");
    }

    [Fact]
    public void CreateProviderFromSources_WithoutEnvironmentId_DoesNotRegisterIConnectionService()
    {
        // Arrange — profile with no environment or no environment ID (direct-URL connection)
        var manager = new DaemonConnectionPoolManager();
        var mockSource = CreateMockSource();
        var mockCredentialStore = new Mock<ISecureCredentialStore>();
        var profile = CreateProfileWithEnvId(environmentId: null);

        // Act
        using var provider = manager.CreateProviderFromSources(
            new[] { mockSource.Object },
            mockCredentialStore.Object,
            profile,
            "https://org.crm.dynamics.com");

        // Assert — no registration; callers must catch and degrade gracefully
        var act = () => provider.GetRequiredService<IConnectionService>();
        act.Should().Throw<InvalidOperationException>(
            "without an environment ID the daemon cannot construct IConnectionService — callers must degrade gracefully");
    }

    // #1827: the saved environment ID names the saved URL's environment only.
    [Fact]
    public void CreateProviderFromSources_ForAnotherEnvironment_HoldsNoConnectionService()
    {
        var manager = new DaemonConnectionPoolManager();
        var profile = CreateProfileWithEnvId("env-saved");

        using var provider = manager.CreateProviderFromSources(
            new[] { CreateMockSource().Object },
            new Mock<ISecureCredentialStore>().Object,
            profile,
            "https://other.crm.dynamics.com");

        provider.GetService<IConnectionService>().Should().BeNull(
            "a provider for another URL must not read the saved environment's connections");
    }

    [Theory]
    [InlineData("https://org.crm.dynamics.com")]
    [InlineData("https://ORG.crm.dynamics.com/")]
    public void CreateProviderFromSources_ForSavedEnvironment_HoldsThatEnvironmentsConnectionService(string url)
    {
        var manager = new DaemonConnectionPoolManager();
        var profile = CreateProfileWithEnvId("env-saved");

        using var provider = manager.CreateProviderFromSources(
            new[] { CreateMockSource().Object },
            new Mock<ISecureCredentialStore>().Object,
            profile,
            url);

        provider.GetRequiredService<IConnectionService>().Should().BeOfType<ConnectionService>()
            .Which.EnvironmentId.Should().Be("env-saved");
    }

    #endregion

    #region Cache Key Tests

    [Fact]
    public void GenerateCacheKey_SameProfilesReordered_ProducesSameKey()
    {
        // Act
        var key1 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a", "b" }, "https://test.crm.dynamics.com");
        var key2 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "b", "a" }, "https://test.crm.dynamics.com");

        // Assert
        key1.Should().Be(key2, "sorted profile names should produce the same cache key");
    }

    [Fact]
    public void GenerateCacheKey_DifferentProfiles_ProducesDifferentKeys()
    {
        // Act
        var key1 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://test.crm.dynamics.com");
        var key2 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "b" }, "https://test.crm.dynamics.com");

        // Assert
        key1.Should().NotBe(key2, "different profiles should produce different cache keys");
    }

    [Fact]
    public void GenerateCacheKey_DifferentEnvironments_ProducesDifferentKeys()
    {
        // Act
        var key1 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://org1.crm.dynamics.com");
        var key2 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://org2.crm.dynamics.com");

        // Assert
        key1.Should().NotBe(key2, "different environments should produce different cache keys");
    }

    [Fact]
    public void GenerateCacheKey_SameEnvironmentWithTrailingSlash_ProducesSameKey()
    {
        // Act
        var key1 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://test.crm.dynamics.com");
        var key2 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://test.crm.dynamics.com/");

        // Assert
        key1.Should().Be(key2, "URLs differing only by trailing slash should produce the same cache key");
    }

    [Fact]
    public void GenerateCacheKey_ProfilesSortedCaseInsensitively()
    {
        // Act - "b" should sort after "A" when using case-insensitive comparison
        var key1 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "b", "A" }, "https://test.crm.dynamics.com");
        var key2 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "A", "b" }, "https://test.crm.dynamics.com");

        // Assert - Both should produce same key due to case-insensitive sorting
        key1.Should().Be(key2, "profiles should be sorted case-insensitively");
        // Note: Profile names preserve their original case in the key (only sorting is case-insensitive)
    }

    [Fact]
    public void GenerateCacheKey_CaseInsensitiveUrl_ProducesSameKey()
    {
        // Act
        var key1 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://TEST.crm.dynamics.com");
        var key2 = DaemonConnectionPoolManager.GenerateCacheKey(new[] { "a" }, "https://test.crm.dynamics.com");

        // Assert
        key1.Should().Be(key2, "URLs should be case-insensitive for cache key generation");
    }

    #endregion
}
