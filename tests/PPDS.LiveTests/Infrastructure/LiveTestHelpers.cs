using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using PPDS.Auth.Credentials;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Resilience;

namespace PPDS.LiveTests.Infrastructure;

/// <summary>
/// Helper methods for creating Dataverse test infrastructure.
/// </summary>
public static class LiveTestHelpers
{
    /// <summary>
    /// Creates an authenticated ServiceClient using client secret credentials.
    /// </summary>
    /// <param name="config">The live test configuration.</param>
    /// <returns>An authenticated, ready ServiceClient.</returns>
    public static async Task<ServiceClient> CreateServiceClientAsync(LiveTestConfiguration config)
    {
        if (!config.HasClientSecretCredentials)
        {
            throw new InvalidOperationException("Client secret credentials are required.");
        }

        using var provider = new ClientSecretCredentialProvider(
            config.ApplicationId!,
            config.ClientSecret!,
            config.TenantId!);

        return await provider.CreateServiceClientAsync(config.DataverseUrl!);
    }

    /// <summary>
    /// Creates a connection source using client secret authentication.
    /// </summary>
    /// <param name="config">The live test configuration.</param>
    /// <param name="name">The connection source name.</param>
    /// <param name="maxPoolSize">Maximum pool size for this source.</param>
    /// <returns>A ServiceClientSource wrapping an authenticated client.</returns>
    public static async Task<ServiceClientSource> CreateConnectionSourceAsync(
        LiveTestConfiguration config,
        string name = "TestConnection",
        int maxPoolSize = 10)
    {
        var client = await CreateServiceClientAsync(config);
        return new ServiceClientSource(client, name, maxPoolSize);
    }

    /// <summary>
    /// Creates a DataverseConnectionPool with default test options.
    /// </summary>
    /// <param name="sources">Connection sources for the pool.</param>
    /// <param name="options">Optional pool options override.</param>
    /// <returns>A configured connection pool.</returns>
    public static DataverseConnectionPool CreateConnectionPool(
        IEnumerable<IConnectionSource> sources,
        ConnectionPoolOptions? options = null)
    {
        var poolOptions = options ?? new ConnectionPoolOptions
        {
            Enabled = true,
            DisableAffinityCookie = true,
            SelectionStrategy = ConnectionSelectionStrategy.ThrottleAware,
            EnableValidation = false, // Disable background validation for tests
            AcquireTimeout = TimeSpan.FromSeconds(30),
            MaxIdleTime = TimeSpan.FromMinutes(5),
            MaxLifetime = TimeSpan.FromMinutes(60)
        };

        var loggerFactory = LoggerFactory.Create(builder => builder.AddDebug());
        var throttleLogger = loggerFactory.CreateLogger<ThrottleTracker>();
        var poolLogger = loggerFactory.CreateLogger<DataverseConnectionPool>();

        var throttleTracker = new ThrottleTracker(throttleLogger);

        return new DataverseConnectionPool(
            sources,
            throttleTracker,
            poolOptions,
            poolLogger);
    }

    /// <summary>
    /// Creates a ThrottleTracker for testing.
    /// </summary>
    /// <returns>A new ThrottleTracker instance.</returns>
    internal static ThrottleTracker CreateThrottleTracker()
    {
        var loggerFactory = LoggerFactory.Create(builder => builder.AddDebug());
        var logger = loggerFactory.CreateLogger<ThrottleTracker>();
        return new ThrottleTracker(logger);
    }

    /// <summary>
    /// Creates a test account record in Dataverse.
    /// </summary>
    /// <param name="config">The live test configuration.</param>
    /// <param name="name">The account name.</param>
    /// <returns>The ID of the created account.</returns>
    public static async Task<Guid> CreateAccountAsync(LiveTestConfiguration config, string name)
    {
        using var client = await CreateServiceClientAsync(config);

        var account = new Entity("account")
        {
            ["name"] = name
        };

        return client.Create(account);
    }

    /// <summary>
    /// Checks if an account record exists in Dataverse.
    /// </summary>
    /// <param name="config">The live test configuration.</param>
    /// <param name="accountId">The account ID to check.</param>
    /// <returns>True if the account exists, false otherwise.</returns>
    public static async Task<bool> AccountExistsAsync(LiveTestConfiguration config, Guid accountId)
    {
        using var client = await CreateServiceClientAsync(config);

        try
        {
            var result = client.Retrieve("account", accountId, new ColumnSet(false));
            return result != null;
        }
        catch (Exception ex) when (IsNotFoundError(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Checks if an exception indicates a record was not found.
    /// Handles FaultException where error text is in Detail, not Message.
    /// </summary>
    private static bool IsNotFoundError(Exception ex)
    {
        // Check the full exception text (includes FaultException.Detail)
        var fullText = ex.ToString();
        return fullText.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
               fullText.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               fullText.Contains("ObjectNotFound", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deletes multiple account records from Dataverse.
    /// Ignores errors for records that don't exist.
    /// </summary>
    /// <param name="config">The live test configuration.</param>
    /// <param name="accountIds">The account IDs to delete.</param>
    public static async Task DeleteAccountsAsync(LiveTestConfiguration config, IEnumerable<Guid> accountIds)
    {
        using var client = await CreateServiceClientAsync(config);

        foreach (var id in accountIds)
        {
            try
            {
                client.Delete("account", id);
            }
            catch (Exception ex) when (IsNotFoundError(ex))
            {
                // Ignore delete errors when record doesn't exist
            }
        }
    }

    /// <summary>
    /// Gets the description field of an account record.
    /// </summary>
    /// <param name="config">The live test configuration.</param>
    /// <param name="accountId">The account ID.</param>
    /// <returns>The description value, or null if not set.</returns>
    public static async Task<string?> GetAccountDescriptionAsync(LiveTestConfiguration config, Guid accountId)
    {
        using var client = await CreateServiceClientAsync(config);

        try
        {
            var result = client.Retrieve("account", accountId, new ColumnSet("description"));
            return result.GetAttributeValue<string>("description");
        }
        catch (Exception ex) when (IsNotFoundError(ex))
        {
            return null;
        }
    }
}
