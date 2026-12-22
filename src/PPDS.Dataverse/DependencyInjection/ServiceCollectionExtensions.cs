using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Metadata;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Query;
using PPDS.Dataverse.Resilience;

namespace PPDS.Dataverse.DependencyInjection
{
    /// <summary>
    /// Extension methods for configuring Dataverse services in an <see cref="IServiceCollection"/>.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Adds Dataverse connection pooling services with a configuration action.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="configure">Action to configure options.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <example>
        /// <code>
        /// services.AddDataverseConnectionPool(options =>
        /// {
        ///     options.Connections.Add(new DataverseConnection("Primary", connectionString));
        ///     options.Pool.MaxPoolSize = 50;
        ///     options.Pool.DisableAffinityCookie = true;
        /// });
        /// </code>
        /// </example>
        public static IServiceCollection AddDataverseConnectionPool(
            this IServiceCollection services,
            Action<DataverseOptions> configure)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            services.Configure(configure);

            RegisterServices(services);

            return services;
        }

        /// <summary>
        /// Adds Dataverse connection pooling services from configuration.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="configuration">The configuration root.</param>
        /// <param name="environment">
        /// Optional environment name. When specified, uses the connections from that
        /// named environment (Environments dictionary) instead of root-level Connections.
        /// When not specified but Environments are defined, uses DefaultEnvironment or the first environment.
        /// </param>
        /// <param name="sectionName">The configuration section name. Default: "Dataverse"</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// <strong>Environment Resolution Order:</strong>
        /// </para>
        /// <list type="number">
        /// <item>Explicit <paramref name="environment"/> parameter (highest priority)</item>
        /// <item>DefaultEnvironment from configuration</item>
        /// <item>First environment if Environments are defined</item>
        /// <item>Root-level Connections (fallback)</item>
        /// </list>
        /// <para>
        /// <strong>Property Inheritance:</strong>
        /// Connections inherit Url and TenantId from their environment, which inherits from root.
        /// Connection-level settings override environment-level, which override root-level.
        /// </para>
        /// </remarks>
        /// <example>
        /// <code>
        /// // Simple single-environment config:
        /// // {
        /// //   "Dataverse": {
        /// //     "TenantId": "your-tenant-id",
        /// //     "Url": "https://org.crm.dynamics.com",
        /// //     "Connections": [{ "Name": "Primary", "ClientId": "...", "ClientSecret": "..." }]
        /// //   }
        /// // }
        /// services.AddDataverseConnectionPool(configuration);
        ///
        /// // Multi-environment config (Url/TenantId inherited to connections):
        /// // {
        /// //   "Dataverse": {
        /// //     "TenantId": "shared-tenant-id",
        /// //     "DefaultEnvironment": "Dev",
        /// //     "Environments": {
        /// //       "Dev": {
        /// //         "Url": "https://dev.crm.dynamics.com",
        /// //         "Connections": [{ "Name": "Primary", "ClientId": "...", "ClientSecret": "..." }]
        /// //       },
        /// //       "QA": {
        /// //         "Url": "https://qa.crm.dynamics.com",
        /// //         "Connections": [{ "Name": "Primary", "ClientId": "...", "ClientSecret": "..." }]
        /// //       }
        /// //     }
        /// //   }
        /// // }
        /// services.AddDataverseConnectionPool(configuration);  // Uses DefaultEnvironment
        /// services.AddDataverseConnectionPool(configuration, environment: "QA");  // Override
        /// </code>
        /// </example>
        public static IServiceCollection AddDataverseConnectionPool(
            this IServiceCollection services,
            IConfiguration configuration,
            string? environment = null,
            string sectionName = "Dataverse")
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            var section = configuration.GetSection(sectionName);

            services.Configure<DataverseOptions>(options =>
            {
                // Bind configuration first
                section.Bind(options);

                // Resolve which connections to use
                if (!string.IsNullOrEmpty(environment))
                {
                    // Explicit environment parameter - use that
                    var env = EnvironmentResolver.GetEnvironment(options, environment);
                    RequireReadableConnections(section, options, env);
                    ApplyEnvironment(options, env);
                }
                else if (options.Environments.Count > 0)
                {
                    // Environments defined but no explicit param - use default resolution
                    var env = EnvironmentResolver.GetDefaultEnvironment(options);
                    RequireReadableConnections(section, options, env);
                    ApplyEnvironment(options, env);
                }
                else
                {
                    RequireReadableConnections(section.GetSection("Connections"));

                    // Root-level Connections - track source index (no environment)
                    TrackConnectionSources(options.Connections, environmentName: null);
                }

                // Inherit Url/TenantId to connections that don't have them set
                foreach (var connection in options.Connections)
                {
                    if (string.IsNullOrEmpty(connection.Url))
                    {
                        connection.Url = options.Url;
                    }
                    if (string.IsNullOrEmpty(connection.TenantId))
                    {
                        connection.TenantId = options.TenantId;
                    }
                }
            });

            RegisterServices(services);

            return services;
        }

        private static void RequireReadableConnections(
            IConfigurationSection section, DataverseOptions options, DataverseEnvironmentOptions env)
        {
            var name = options.Environments.First(e => ReferenceEquals(e.Value, env)).Key;
            RequireReadableConnections(section.GetSection("Environments").GetSection(name).GetSection("Connections"));
        }

        /// <summary>
        /// Refuses a connection with a value that cannot be converted, such as an unknown AuthType. Binding a list
        /// leaves such an entry out without an error, so the pool would run without it. Binding the entry itself
        /// reports the value and where it is.
        /// </summary>
        private static void RequireReadableConnections(IConfigurationSection connections)
        {
            foreach (var connection in connections.GetChildren())
            {
                try
                {
                    connection.Get<DataverseConnection>();
                }
                catch (InvalidOperationException ex)
                {
                    throw new ConfigurationException($"A Dataverse connection in the configuration cannot be read. {ex.Message}", ex);
                }
            }
        }

        /// <summary>
        /// Applies environment settings to the root options.
        /// </summary>
        private static void ApplyEnvironment(DataverseOptions options, DataverseEnvironmentOptions env)
        {
            // Copy environment connections to root level for the pool to use
            options.Connections = env.Connections;

            // Track source environment and index on each connection for error messages
            TrackConnectionSources(options.Connections, env.Name);

            // Environment-level Url/TenantId override root if present
            if (!string.IsNullOrEmpty(env.Url))
            {
                options.Url = env.Url;
            }
            if (!string.IsNullOrEmpty(env.TenantId))
            {
                options.TenantId = env.TenantId;
            }
        }

        /// <summary>
        /// Tracks the source environment and index on each connection for error messages.
        /// </summary>
        private static void TrackConnectionSources(List<DataverseConnection> connections, string? environmentName)
        {
            for (int i = 0; i < connections.Count; i++)
            {
                connections[i].SourceEnvironment = environmentName;
                connections[i].SourceIndex = i;
            }
        }

        private static void RegisterServices(IServiceCollection services)
        {
            // Register shared services (used by both library and CLI)
            services.RegisterDataverseServices();

            // Connection pool (singleton - long-lived, manages DOP tracking)
            // Registered separately because CLI uses a factory delegate for IConnectionSource[].
            // The factory names the DataverseOptions-based constructor rather than leaving the
            // choice between the two public constructors to the container.
            services.AddSingleton<IDataverseConnectionPool>(sp => new DataverseConnectionPool(
                sp.GetRequiredService<IOptions<DataverseOptions>>(),
                sp.GetRequiredService<IThrottleTracker>(),
                sp.GetRequiredService<ILogger<DataverseConnectionPool>>()));
        }

        /// <summary>
        /// Registers core Dataverse services including throttle tracking and pool-consuming services.
        /// Called by both library registration and CLI ProfileServiceFactory.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This method exists to prevent DI registration divergence between library and CLI.
        /// When adding a new service that should be available in CLI, add it here.
        /// </para>
        /// <para>
        /// <strong>Note:</strong> <see cref="IDataverseConnectionPool"/> is NOT registered here because
        /// the library and CLI use different construction patterns:
        /// <list type="bullet">
        /// <item>Library: Factory delegate over the <see cref="DataverseOptions"/>-based constructor</item>
        /// <item>CLI: Factory delegate with <c>IConnectionSource[]</c> from auth profiles</item>
        /// </list>
        /// </para>
        /// </remarks>
        /// <param name="services">The service collection.</param>
        /// <returns>The service collection for chaining.</returns>
        public static IServiceCollection RegisterDataverseServices(this IServiceCollection services)
        {
            // Throttle tracker (singleton - shared state for throttle detection)
            services.AddSingleton<IThrottleTracker, ThrottleTracker>();

            // Pool-consuming services (transient - stateless, get pool connection per operation)
            services.AddTransient<IBulkOperationExecutor, BulkOperationExecutor>();
            services.AddTransient<IMetadataQueryService, DataverseMetadataQueryService>();
            services.AddTransient<SchemaValidator>();
            services.AddTransient<IQueryExecutor, QueryExecutor>();

            // Cached metadata provider (singleton - per-session cache for IntelliSense)
            services.AddSingleton<ICachedMetadataProvider, CachedMetadataProvider>();

            // NOTE: Domain services (ISolutionService, IPluginTraceService, IWebResourceService,
            // IEnvironmentVariableService, IImportJobService, IMetadataAuthoringService, IUserService,
            // IRoleService, IFlowService, IConnectionReferenceService, IDeploymentSettingsService,
            // IComponentNameResolver) are registered by PPDS.Cli.Services.ServiceRegistration
            // (AddCliApplicationServices) — they have been relocated out of this library per
            // Constitution A1 (layering: PPDS.Dataverse is the infrastructure port and must not
            // hold domain/application services).

            return services;
        }
    }
}
