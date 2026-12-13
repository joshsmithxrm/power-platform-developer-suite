using System.IO;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Auth.Profiles;
using PPDS.Cli.Services.Settings;
using PPDS.Cli.Tests.Mocks;
using PPDS.Cli.Tui;
using Xunit;
using PPDS.Tests.Shared;

namespace PPDS.Cli.Tests.Tui;

/// <summary>
/// Tests for InteractiveSession lifecycle management.
/// These tests enable autonomous TUI iteration by Claude.
/// </summary>
[Trait("Category", "TuiUnit")]
public sealed class InteractiveSessionLifecycleTests : IDisposable
{
    private readonly TempProfileStore _tempStore;
    private readonly MockServiceProviderFactory _mockFactory;
    private readonly EnvironmentConfigStore _envConfigStore;
    private readonly string _envConfigPath;

    public InteractiveSessionLifecycleTests()
    {
        _tempStore = new TempProfileStore();
        _mockFactory = new MockServiceProviderFactory();
        // Use a temp file path to avoid reading the user's real environment config,
        // which may contain duplicate labels that trip ProfileResolutionService validation.
        _envConfigPath = Path.GetTempFileName();
        File.Delete(_envConfigPath); // Ensure the file doesn't exist so LoadAsync returns empty
        _envConfigStore = new EnvironmentConfigStore(_envConfigPath);
    }

    public void Dispose()
    {
        _tempStore.Dispose();
        _envConfigStore.Dispose();
        try { File.Delete(_envConfigPath); } catch (IOException) { /* Best-effort temp file cleanup */ }
    }

    #region Initialization Tests

    [Fact]
    public async Task InitializeAsync_WithActiveProfile_SetsEnvironmentWithoutConnecting()
    {
        // Arrange
        var profile = TempProfileStore.CreateTestProfile(
            "TestProfile",
            environmentUrl: "https://test.crm.dynamics.com",
            environmentName: "Test Env");
        await _tempStore.SeedProfilesAsync("TestProfile", profile);

        var session = new InteractiveSession(
            profileName: null, // Use active
            _tempStore.Store,
            _envConfigStore,
            new TuiStateStore(Path.GetTempFileName()),
            _mockFactory);

        string? eventUrl = null;
        string? eventName = null;
        session.EnvironmentChanged += (url, name) =>
        {
            eventUrl = url;
            eventName = name;
        };

        // Act
        await session.InitializeAsync();

        // Assert - Uses lazy loading: no factory call until first query
        Assert.Empty(_mockFactory.CreationLog);

        // Assert - But environment info is set and event is fired
        Assert.Equal("https://test.crm.dynamics.com", eventUrl);
        Assert.Equal("Test Env", eventName);
        Assert.Equal("Test Env", session.CurrentEnvironmentDisplayName);
    }

    [Fact]
    public async Task InitializeAsync_WithNoActiveProfile_SkipsWarm()
    {
        // Arrange - Empty profile store with no active profile
        var session = new InteractiveSession(
            profileName: null,
            _tempStore.Store,
            _envConfigStore,
            new TuiStateStore(Path.GetTempFileName()),
            _mockFactory);

        // Act
        await session.InitializeAsync();

        // Assert - No provider created since there's no profile
        Assert.Empty(_mockFactory.CreationLog);
    }

    [Fact]
    public async Task InitializeAsync_WithSpecificProfile_SetsProfileWithoutConnecting()
    {
        // Arrange
        var profile1 = TempProfileStore.CreateTestProfile(
            "Profile1",
            environmentUrl: "https://env1.crm.dynamics.com",
            environmentName: "Env 1");
        var profile2 = TempProfileStore.CreateTestProfile(
            "Profile2",
            environmentUrl: "https://env2.crm.dynamics.com",
            environmentName: "Env 2");
        await _tempStore.SeedProfilesAsync("Profile1", profile1, profile2);

        var session = new InteractiveSession(
            profileName: "Profile2", // Explicit profile
            _tempStore.Store,
            _envConfigStore,
            new TuiStateStore(Path.GetTempFileName()),
            _mockFactory);

        string? eventUrl = null;
        string? eventName = null;
        session.EnvironmentChanged += (url, name) =>
        {
            eventUrl = url;
            eventName = name;
        };

        // Act
        await session.InitializeAsync();

        // Assert - Uses lazy loading: no factory call until first query
        Assert.Empty(_mockFactory.CreationLog);

        // Assert - Environment event fired with Profile2's environment
        Assert.Equal("https://env2.crm.dynamics.com", eventUrl);
        Assert.Equal("Env 2", eventName);
        Assert.Equal("Profile2", session.CurrentProfileName);
    }

    #endregion

    #region Provider Lifecycle Tests

    [Fact]
    public async Task GetServiceProviderAsync_CreatesProviderOnFirstCall()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act
        await session.GetServiceProviderAsync("https://test.crm.dynamics.com");

        // Assert
        Assert.Single(_mockFactory.CreationLog);
        Assert.Equal("https://test.crm.dynamics.com", _mockFactory.CreationLog[0].EnvironmentUrl);
    }

    [Fact]
    public async Task GetServiceProviderAsync_ReusesSameUrlProvider()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        const string url = "https://test.crm.dynamics.com";

        // Act - Call twice with same URL
        var provider1 = await session.GetServiceProviderAsync(url);
        var provider2 = await session.GetServiceProviderAsync(url);

        // Assert - Should reuse the same provider (only one factory call)
        Assert.Single(_mockFactory.CreationLog);
        Assert.Same(provider1, provider2);
    }

    [Fact]
    public async Task GetServiceProviderAsync_RecreatesForDifferentUrl()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act
        await session.GetServiceProviderAsync("https://env1.crm.dynamics.com");
        await session.GetServiceProviderAsync("https://env2.crm.dynamics.com");

        // Assert - Should create two providers
        Assert.Equal(2, _mockFactory.CreationLog.Count);
        Assert.Equal("https://env1.crm.dynamics.com", _mockFactory.CreationLog[0].EnvironmentUrl);
        Assert.Equal("https://env2.crm.dynamics.com", _mockFactory.CreationLog[1].EnvironmentUrl);
    }

    #endregion

    #region Profile Switching Tests

    [Fact]
    public async Task SetActiveProfileAsync_UpdatesProfileName()
    {
        // Arrange
        var profile1 = TempProfileStore.CreateTestProfile(
            "Profile1",
            environmentUrl: "https://env1.crm.dynamics.com");
        var profile2 = TempProfileStore.CreateTestProfile(
            "Profile2",
            environmentUrl: "https://env2.crm.dynamics.com");
        await _tempStore.SeedProfilesAsync("Profile1", profile1, profile2);

        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        await session.InitializeAsync();
        _mockFactory.Reset();

        // Act
        await session.SetActiveProfileAsync(
            "Profile2",
            "https://env2.crm.dynamics.com",
            "Env 2");

        // Assert - New provider should use Profile2
        // The re-warm is fire-and-forget, but we can verify the profile name
        // by calling GetServiceProviderAsync explicitly
        await session.GetServiceProviderAsync("https://env2.crm.dynamics.com");
        Assert.Contains(_mockFactory.CreationLog, c => c.ProfileName == "Profile2");
    }

    [Fact]
    public async Task SetActiveProfileAsync_SameProfile_KeepsItsProvider()
    {
        // Arrange
        var profile = TempProfileStore.CreateTestProfile(
            "TestProfile",
            environmentUrl: "https://test.crm.dynamics.com");
        await _tempStore.SeedProfilesAsync("TestProfile", profile);

        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        var original = await session.GetServiceProviderAsync("https://test.crm.dynamics.com");
        _mockFactory.Reset();

        // Act - Select the profile that is already the default, by name
        await session.SetActiveProfileAsync(
            "TestProfile",
            "https://test.crm.dynamics.com");

        // Assert - Providers are cached by the profile's sign-in identity (#1825), which selecting it again does not
        // change, so the provider is the same whether the profile is named or used as the default.
        Assert.Same(original, await session.GetServiceProviderAsync("https://test.crm.dynamics.com", "TestProfile", CancellationToken.None));
        Assert.Empty(_mockFactory.CreationLog);
    }

    [Fact]
    public async Task SetActiveProfileAsync_FiresEnvironmentChangedEvent()
    {
        // Arrange
        var profile = TempProfileStore.CreateTestProfile(
            "TestProfile",
            environmentUrl: "https://test.crm.dynamics.com");
        await _tempStore.SeedProfilesAsync("TestProfile", profile);

        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        var changed = new TaskCompletionSource<(string? Url, string? Name)>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.EnvironmentChanged += (url, name) => changed.TrySetResult((url, name));

        // Act
        await session.SetActiveProfileAsync(
            "TestProfile",
            "https://test.crm.dynamics.com",
            "Test Environment");

        var (receivedUrl, receivedName) = await HangBackstop.WaitAsync(changed.Task, "the EnvironmentChanged event");

        // Assert
        Assert.Equal("https://test.crm.dynamics.com", receivedUrl);
        Assert.Equal("Test Environment", receivedName);
    }

    #endregion

    #region UpdateDisplayedEnvironment Tests

    [Fact]
    public void UpdateDisplayedEnvironment_FiresEventWithCorrectValues()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        string? eventUrl = null;
        string? eventName = null;
        session.EnvironmentChanged += (url, name) =>
        {
            eventUrl = url;
            eventName = name;
        };

        // Act
        session.UpdateDisplayedEnvironment("https://dev.crm.dynamics.com", "Dev Env");

        // Assert
        Assert.Equal("https://dev.crm.dynamics.com", eventUrl);
        Assert.Equal("Dev Env", eventName);
    }

    [Fact]
    public void UpdateDisplayedEnvironment_UpdatesProperties()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act
        session.UpdateDisplayedEnvironment("https://dev.crm.dynamics.com", "Dev Env");

        // Assert
        Assert.Equal("https://dev.crm.dynamics.com", session.CurrentEnvironmentUrl);
        Assert.Equal("Dev Env", session.CurrentEnvironmentDisplayName);
    }

    [Fact]
    public void UpdateDisplayedEnvironment_NoOpsWhenUnchanged()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        session.UpdateDisplayedEnvironment("https://dev.crm.dynamics.com", "Dev Env");

        var eventCount = 0;
        session.EnvironmentChanged += (_, _) => eventCount++;

        // Act - call again with same values
        session.UpdateDisplayedEnvironment("https://dev.crm.dynamics.com", "Dev Env");

        // Assert - event should NOT fire
        Assert.Equal(0, eventCount);
    }

    [Fact]
    public void UpdateDisplayedEnvironment_DoesNotPersistToProfile()
    {
        // Arrange - session with no seeded profiles (no real profile store backing)
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act - should not throw even without a real profile store
        var exception = Record.Exception(() =>
            session.UpdateDisplayedEnvironment("https://dev.crm.dynamics.com", "Dev Env"));

        // Assert - no file I/O attempted (no exception from empty store)
        Assert.Null(exception);
        Assert.Empty(_mockFactory.CreationLog); // No providers created
    }

    #endregion

    #region Environment Switching Tests

    [Fact]
    public async Task SetEnvironmentAsync_UpdatesCurrentEnvironmentUrl()
    {
        // Arrange - Need an active profile for SetEnvironmentAsync to work
        var profile = TempProfileStore.CreateTestProfile(
            "TestProfile",
            environmentUrl: "https://old.crm.dynamics.com");
        await _tempStore.SeedProfilesAsync("TestProfile", profile);

        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act
        await session.SetEnvironmentAsync(
            "https://new.crm.dynamics.com",
            "New Environment");

        // Assert
        Assert.Equal("https://new.crm.dynamics.com", session.CurrentEnvironmentUrl);
        Assert.Equal("New Environment", session.CurrentEnvironmentDisplayName);
    }

    [Fact]
    public async Task SetEnvironmentAsync_PreWarmsNewEnvironment()
    {
        // Arrange - Need an active profile for SetEnvironmentAsync to work
        var profile = TempProfileStore.CreateTestProfile(
            "TestProfile",
            environmentUrl: "https://old.crm.dynamics.com");
        await _tempStore.SeedProfilesAsync("TestProfile", profile);

        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        var oldProvider = await session.GetServiceProviderAsync("https://old.crm.dynamics.com");
        _mockFactory.Reset();

        // Act
        await session.SetEnvironmentAsync(
            "https://new.crm.dynamics.com",
            "New Environment");

        await HangBackstop.WaitAsync(_mockFactory.FirstCreationSinceReset, "the pre-warm to create a provider");

        // Assert - Should have created new provider (pre-warm)
        Assert.True(_mockFactory.CreationLog.Count >= 1);
        Assert.Equal("https://new.crm.dynamics.com", _mockFactory.CreationLog[0].EnvironmentUrl);

        // Old provider should still be cached (not invalidated)
        var oldProvider2 = await session.GetServiceProviderAsync("https://old.crm.dynamics.com");
        Assert.Same(oldProvider, oldProvider2);
    }

    #endregion

    #region Disposal Tests

    [Fact]
    public async Task DisposeAsync_Completes_WhenProvidersDisposePromptly()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        await session.GetServiceProviderAsync("https://test.crm.dynamics.com");

        // Act & Assert - DisposeAsync completes. The product bounds a slow provider's disposal with its own
        // DisposeTimeout; this test's providers dispose at once, so a fixed wall-clock budget here would only
        // measure runner load. The hang guard catches a disposal that never completes.
        await HangBackstop.WaitAsync(session.DisposeAsync().AsTask(), "DisposeAsync to complete");
    }

    [Fact]
    public async Task DisposeAsync_StopsWaitingForAProviderWhoseDisposalNeverCompletes()
    {
        // Arrange - a provider holding a service whose async disposal never completes. Only the product's
        // own DisposeTimeout lets session disposal finish; the hang guard catches a session that waits forever.
        var hanging = new NeverCompletingAsyncDisposable();
        var factory = new MockServiceProviderFactory(services => { services.AddSingleton(_ => hanging.Track()); return services; });
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), factory);
        var provider = await session.GetServiceProviderAsync("https://test.crm.dynamics.com");
        provider.GetRequiredService<NeverCompletingAsyncDisposable>();

        try
        {
            // Act
            await HangBackstop.WaitAsync(session.DisposeAsync().AsTask(), "DisposeAsync to give up on the hanging provider");

            // Assert - disposal of the provider started and is still pending, so the timeout path ran.
            Assert.True(hanging.DisposeStarted.IsCompleted);
            Assert.False(hanging.Release.Task.IsCompleted);
        }
        finally
        {
            hanging.Release.TrySetResult();
        }
    }

    private sealed class NeverCompletingAsyncDisposable : IAsyncDisposable
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task DisposeStarted => _started.Task;
        public NeverCompletingAsyncDisposable Track() => this;
        public async ValueTask DisposeAsync()
        {
            _started.TrySetResult();
            await Release.Task;
        }
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        await session.GetServiceProviderAsync("https://test.crm.dynamics.com");

        // Act - Dispose twice
        await session.DisposeAsync();
        await session.DisposeAsync(); // Should not throw

        // Assert - If we got here without exception, the test passed
        Assert.True(true);
    }

    #endregion

    #region ConfigChanged Event Tests

    [Fact]
    public void NotifyConfigChanged_FiresConfigChangedEvent()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        var fired = false;
        session.ConfigChanged += () => fired = true;

        // Act
        session.NotifyConfigChanged();

        // Assert
        Assert.True(fired);
    }

    [Fact]
    public void NotifyConfigChanged_NoSubscribers_DoesNotThrow()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act & Assert - should not throw
        var ex = Record.Exception(() => session.NotifyConfigChanged());
        Assert.Null(ex);
    }

    #endregion

    #region Error Handling Tests

    [Fact]
    public async Task GetServiceProviderAsync_WhenFactoryThrows_PropagatesException()
    {
        // Arrange
        var expectedException = new InvalidOperationException("Connection failed");
        _mockFactory.ExceptionToThrow = expectedException;

        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act & Assert
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.GetServiceProviderAsync("https://test.crm.dynamics.com"));
        Assert.Same(expectedException, exception);
    }

    [Fact]
    public async Task InvalidateAsync_WhenNoProvider_DoesNotThrow()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);

        // Act & Assert - Should not throw
        await session.InvalidateAsync();
        Assert.True(true);
    }

    [Fact]
    public async Task GetServiceProviderAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        // Arrange
        var session = new InteractiveSession(null, _tempStore.Store, _envConfigStore, new TuiStateStore(Path.GetTempFileName()), _mockFactory);
        await session.DisposeAsync();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => session.GetServiceProviderAsync("https://test.crm.dynamics.com"));
    }

    #endregion
}
