using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.ServiceModel;
using System.ServiceModel.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.DependencyInjection;
using PPDS.Dataverse.Pooling;
using PPDS.Dataverse.Progress;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;
using PPDS.Internal;

namespace PPDS.Dataverse.BulkOperations
{
    /// <summary>
    /// Executes bulk operations using modern Dataverse APIs.
    /// Uses CreateMultipleRequest, UpdateMultipleRequest, UpsertMultipleRequest for optimal performance.
    /// </summary>
    internal sealed class BulkOperationExecutor : IBulkOperationExecutor
    {
        /// <summary>
        /// Maximum number of retries when connection pool is exhausted in GetClientWithRetryAsync.
        /// This provides a safety net before propagating to the outer retry loop in
        /// ExecuteBatchWithThrottleHandlingAsync, which handles PoolExhaustedException with
        /// unlimited retries (pool exhaustion is always transient).
        /// </summary>
        private const int MaxPoolExhaustionRetries = 3;

        /// <summary>
        /// Maximum number of retries for bulk operation infrastructure race conditions.
        /// This covers TVP race conditions (SQL 3732/2766) and stored procedure creation race (SQL 2812).
        /// </summary>
        private const int MaxBulkInfrastructureRetries = 3;

        /// <summary>
        /// Maximum number of retries for SQL deadlock errors.
        /// </summary>
        private const int MaxDeadlockRetries = 3;

        /// <summary>
        /// Maximum number of pre-flight throttle check attempts before proceeding anyway.
        /// This prevents infinite loops when the pool keeps returning throttled connections.
        /// </summary>
        private const int MaxPreFlightAttempts = 10;

        /// <summary>
        /// CRM error code for generic SQL error wrapper that may contain TVP race condition.
        /// </summary>
        private const int SqlErrorCode = unchecked((int)0x80044150);

        /// <summary>
        /// Fallback Retry-After duration when not provided by the server.
        /// </summary>
        private static readonly TimeSpan FallbackRetryAfter = TimeSpan.FromSeconds(30);

        /// <summary>
        /// JSON serializer options for parsing BulkApiErrorDetails.
        /// Case-insensitive to match Newtonsoft.Json default behavior.
        /// </summary>
        private static readonly JsonSerializerOptions BulkApiErrorDetailJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly IDataverseConnectionPool _connectionPool;
        private readonly IThrottleTracker _throttleTracker;
        private readonly DataverseOptions _options;
        private readonly ILogger<BulkOperationExecutor> _logger;
        private readonly ConcurrentDictionary<string, bool> _standardTables = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The operation and table of each bulk message that Dataverse said it does not have for that table.</summary>
        private readonly ConcurrentDictionary<(string Operation, string Table), bool> _withoutBulkMessage = new();

        /// <summary>
        /// Gets or sets an optional adaptive batch sizer that dynamically adjusts batch sizes
        /// based on observed execution times. When null, the fixed <see cref="BulkOperationOptions.BatchSize"/>
        /// is used for all batches.
        /// </summary>
        public AdaptiveBatchSizer? AdaptiveSizer { get; set; }

        /// <summary>
        /// Gets or sets an optional adaptive throttle manager that dynamically adjusts the
        /// degree of parallelism based on 429 (service protection limit) responses.
        /// When null, throttle events are handled by the existing retry logic without
        /// adjusting parallelism. Complementary to <see cref="AdaptiveSizer"/>: that adjusts
        /// batch SIZE, this adjusts thread COUNT.
        /// </summary>
        public AdaptiveThrottleManager? ThrottleManager { get; set; }

        /// <summary>
        /// Initializes a new instance of the <see cref="BulkOperationExecutor"/> class.
        /// </summary>
        /// <param name="connectionPool">The connection pool.</param>
        /// <param name="throttleTracker">The throttle tracker for pre-flight throttle checks.</param>
        /// <param name="options">Configuration options.</param>
        /// <param name="logger">Logger instance.</param>
        public BulkOperationExecutor(
            IDataverseConnectionPool connectionPool,
            IThrottleTracker throttleTracker,
            IOptions<DataverseOptions> options,
            ILogger<BulkOperationExecutor> logger)
        {
            _connectionPool = connectionPool ?? throw new ArgumentNullException(nameof(connectionPool));
            _throttleTracker = throttleTracker ?? throw new ArgumentNullException(nameof(throttleTracker));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <inheritdoc />
        public async Task<BulkOperationResult> CreateMultipleAsync(
            string entityLogicalName,
            IEnumerable<Entity> entities,
            BulkOperationOptions? options = null,
            DataverseClientOptions? clientOptions = null,
            IProgress<ProgressSnapshot>? progress = null,
            CancellationToken cancellationToken = default)
        {
            options ??= _options.BulkOperations;
            var entityList = entities.ToList();

            // Get connection info for logging only - release immediately to avoid holding pool slot
            int recommended;
            {
                await using var infoClient = await _connectionPool.GetClientAsync(options: clientOptions, cancellationToken: cancellationToken);
                recommended = infoClient.RecommendedDegreesOfParallelism;
            }

            var stopwatch = Stopwatch.StartNew();
            var batches = Batch(entityList, GetEffectiveBatchSize(options)).ToList();
            var tracker = new ProgressTracker(entityList.Count);
            using var run = new BatchRun(options, cancellationToken);

            // Determine parallelism: user override or pool's DOP-based recommendation
            var parallelism = options.MaxParallelBatches ?? _connectionPool.GetTotalRecommendedParallelism();

            _logger.LogInformation(
                "CreateMultiple starting. Entity: {Entity}, Count: {Count}, Batches: {Batches}, ElasticTable: {ElasticTable}, " +
                "Parallelism: {Parallelism}, Recommended: {Recommended}",
                entityLogicalName, entityList.Count, batches.Count, options.ElasticTable,
                options.MaxParallelBatches.HasValue ? $"Fixed({parallelism})" : $"DOP({parallelism})",
                recommended);

            BulkOperationResult result;

            if (batches.Count <= 1 || parallelism <= 1)
            {
                // Sequential execution for single batch or when parallelism unavailable
                result = await ExecuteBatchesSequentiallyAsync(
                    batches,
                    (batch, ct) => ExecuteCreateMultipleBatchAsync(entityLogicalName, batch, options, clientOptions, progress, run, ct),
                    run,
                    tracker,
                    progress,
                    cancellationToken);
            }
            else
            {
                // Pool-managed parallel execution - pool semaphore limits concurrency
                result = await ExecuteBatchesParallelAsync(
                    batches,
                    (batch, ct) => ExecuteCreateMultipleBatchAsync(entityLogicalName, batch, options, clientOptions, progress, run, ct),
                    run,
                    tracker,
                    progress,
                    cancellationToken);
            }

            result = await WithNothingWrittenAsync(result, entityLogicalName, options, clientOptions, cancellationToken);
            stopwatch.Stop();
            result = result with { Duration = stopwatch.Elapsed };

            _logger.LogInformation(
                "CreateMultiple completed. Entity: {Entity}, Success: {Success}, Failed: {Failed}, NotAttempted: {NotAttempted}, Duration: {Duration}ms",
                entityLogicalName, result.SuccessCount, result.FailureCount, result.NotAttemptedCount, stopwatch.ElapsedMilliseconds);

            return result;
        }

        /// <inheritdoc />
        public async Task<BulkOperationResult> UpdateMultipleAsync(
            string entityLogicalName,
            IEnumerable<Entity> entities,
            BulkOperationOptions? options = null,
            DataverseClientOptions? clientOptions = null,
            IProgress<ProgressSnapshot>? progress = null,
            CancellationToken cancellationToken = default)
        {
            options ??= _options.BulkOperations;
            var entityList = entities.ToList();

            // Get connection info for logging only - release immediately to avoid holding pool slot
            int recommended;
            {
                await using var infoClient = await _connectionPool.GetClientAsync(options: clientOptions, cancellationToken: cancellationToken);
                recommended = infoClient.RecommendedDegreesOfParallelism;
            }

            var stopwatch = Stopwatch.StartNew();
            var batches = Batch(entityList, GetEffectiveBatchSize(options)).ToList();
            var tracker = new ProgressTracker(entityList.Count);
            using var run = new BatchRun(options, cancellationToken);

            // Determine parallelism: user override or pool's DOP-based recommendation
            var parallelism = options.MaxParallelBatches ?? _connectionPool.GetTotalRecommendedParallelism();

            _logger.LogInformation(
                "UpdateMultiple starting. Entity: {Entity}, Count: {Count}, Batches: {Batches}, ElasticTable: {ElasticTable}, " +
                "Parallelism: {Parallelism}, Recommended: {Recommended}",
                entityLogicalName, entityList.Count, batches.Count, options.ElasticTable,
                options.MaxParallelBatches.HasValue ? $"Fixed({parallelism})" : $"DOP({parallelism})",
                recommended);

            BulkOperationResult result;

            if (batches.Count <= 1 || parallelism <= 1)
            {
                // Sequential execution for single batch or when parallelism unavailable
                result = await ExecuteBatchesSequentiallyAsync(
                    batches,
                    (batch, ct) => ExecuteUpdateMultipleBatchAsync(entityLogicalName, batch, options, clientOptions, progress, run, ct),
                    run,
                    tracker,
                    progress,
                    cancellationToken);
            }
            else
            {
                // Pool-managed parallel execution - pool semaphore limits concurrency
                result = await ExecuteBatchesParallelAsync(
                    batches,
                    (batch, ct) => ExecuteUpdateMultipleBatchAsync(entityLogicalName, batch, options, clientOptions, progress, run, ct),
                    run,
                    tracker,
                    progress,
                    cancellationToken);
            }

            result = await WithNothingWrittenAsync(result, entityLogicalName, options, clientOptions, cancellationToken);
            stopwatch.Stop();
            result = result with { Duration = stopwatch.Elapsed };

            _logger.LogInformation(
                "UpdateMultiple completed. Entity: {Entity}, Success: {Success}, Failed: {Failed}, NotAttempted: {NotAttempted}, Duration: {Duration}ms",
                entityLogicalName, result.SuccessCount, result.FailureCount, result.NotAttemptedCount, stopwatch.ElapsedMilliseconds);

            return result;
        }

        /// <inheritdoc />
        public async Task<BulkOperationResult> UpsertMultipleAsync(
            string entityLogicalName,
            IEnumerable<Entity> entities,
            BulkOperationOptions? options = null,
            DataverseClientOptions? clientOptions = null,
            IProgress<ProgressSnapshot>? progress = null,
            CancellationToken cancellationToken = default)
        {
            options ??= _options.BulkOperations;
            var entityList = entities.ToList();

            // Get connection info for logging only - release immediately to avoid holding pool slot
            int recommended;
            {
                await using var infoClient = await _connectionPool.GetClientAsync(options: clientOptions, cancellationToken: cancellationToken);
                recommended = infoClient.RecommendedDegreesOfParallelism;
            }

            var stopwatch = Stopwatch.StartNew();
            var batches = Batch(entityList, GetEffectiveBatchSize(options)).ToList();
            var tracker = new ProgressTracker(entityList.Count);
            using var run = new BatchRun(options, cancellationToken);

            // Determine parallelism: user override or pool's DOP-based recommendation
            var parallelism = options.MaxParallelBatches ?? _connectionPool.GetTotalRecommendedParallelism();

            _logger.LogInformation(
                "UpsertMultiple starting. Entity: {Entity}, Count: {Count}, Batches: {Batches}, ElasticTable: {ElasticTable}, " +
                "Parallelism: {Parallelism}, Recommended: {Recommended}",
                entityLogicalName, entityList.Count, batches.Count, options.ElasticTable,
                options.MaxParallelBatches.HasValue ? $"Fixed({parallelism})" : $"DOP({parallelism})",
                recommended);

            BulkOperationResult result;

            if (batches.Count <= 1 || parallelism <= 1)
            {
                // Sequential execution for single batch or when parallelism unavailable
                result = await ExecuteBatchesSequentiallyAsync(
                    batches,
                    (batch, ct) => ExecuteUpsertMultipleBatchAsync(entityLogicalName, batch, options, clientOptions, progress, run, ct),
                    run,
                    tracker,
                    progress,
                    cancellationToken);
            }
            else
            {
                // Pool-managed parallel execution - pool semaphore limits concurrency
                result = await ExecuteBatchesParallelAsync(
                    batches,
                    (batch, ct) => ExecuteUpsertMultipleBatchAsync(entityLogicalName, batch, options, clientOptions, progress, run, ct),
                    run,
                    tracker,
                    progress,
                    cancellationToken);
            }

            result = await WithNothingWrittenAsync(result, entityLogicalName, options, clientOptions, cancellationToken);
            stopwatch.Stop();
            result = result with { Duration = stopwatch.Elapsed };

            _logger.LogInformation(
                "UpsertMultiple completed. Entity: {Entity}, Success: {Success}, Failed: {Failed}, NotAttempted: {NotAttempted}, Duration: {Duration}ms",
                entityLogicalName, result.SuccessCount, result.FailureCount, result.NotAttemptedCount, stopwatch.ElapsedMilliseconds);

            return result;
        }

        /// <inheritdoc />
        public async Task<BulkOperationResult> DeleteMultipleAsync(
            string entityLogicalName,
            IEnumerable<Guid> ids,
            BulkOperationOptions? options = null,
            DataverseClientOptions? clientOptions = null,
            IProgress<ProgressSnapshot>? progress = null,
            CancellationToken cancellationToken = default)
        {
            options ??= _options.BulkOperations;
            var idList = ids.ToList();

            // Get connection info for logging only - release immediately to avoid holding pool slot
            int recommended;
            {
                await using var infoClient = await _connectionPool.GetClientAsync(options: clientOptions, cancellationToken: cancellationToken);
                recommended = infoClient.RecommendedDegreesOfParallelism;
            }

            var stopwatch = Stopwatch.StartNew();
            var batches = Batch(idList, GetEffectiveBatchSize(options)).ToList();
            var tracker = new ProgressTracker(idList.Count);
            using var run = new BatchRun(options, cancellationToken);

            // Select the appropriate batch execution function based on table type
            Func<List<Guid>, CancellationToken, Task<BulkOperationResult>> executeBatch = options.ElasticTable
                ? (batch, ct) => ExecuteElasticDeleteBatchAsync(entityLogicalName, batch, options, clientOptions, run, ct)
                : (batch, ct) => ExecuteStandardDeleteBatchAsync(entityLogicalName, batch, options, clientOptions, run, ct);

            // Determine parallelism: user override or pool's DOP-based recommendation
            var parallelism = options.MaxParallelBatches ?? _connectionPool.GetTotalRecommendedParallelism();

            _logger.LogInformation(
                "DeleteMultiple starting. Entity: {Entity}, Count: {Count}, Batches: {Batches}, ElasticTable: {ElasticTable}, " +
                "Parallelism: {Parallelism}, Recommended: {Recommended}",
                entityLogicalName, idList.Count, batches.Count, options.ElasticTable,
                options.MaxParallelBatches.HasValue ? $"Fixed({parallelism})" : $"DOP({parallelism})",
                recommended);

            BulkOperationResult result;

            if (batches.Count <= 1 || parallelism <= 1)
            {
                // Sequential execution for single batch or when parallelism unavailable
                result = await ExecuteBatchesSequentiallyAsync(batches, executeBatch, run, tracker, progress, cancellationToken);
            }
            else
            {
                // Pool-managed parallel execution - pool semaphore limits concurrency
                result = await ExecuteBatchesParallelAsync(batches, executeBatch, run, tracker, progress, cancellationToken);
            }

            stopwatch.Stop();
            result = result with { Duration = stopwatch.Elapsed };

            _logger.LogInformation(
                "DeleteMultiple completed. Entity: {Entity}, Success: {Success}, Failed: {Failed}, NotAttempted: {NotAttempted}, Duration: {Duration}ms",
                entityLogicalName, result.SuccessCount, result.FailureCount, result.NotAttemptedCount, stopwatch.ElapsedMilliseconds);

            return result;
        }

        /// <summary>
        /// Gets a connection from the pool with retry logic for pool exhaustion.
        /// </summary>
        /// <param name="clientOptions">Optional per-request connection options (e.g., CallerId for impersonation).</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A pooled client.</returns>
        /// <exception cref="PoolExhaustedException">Thrown when the pool remains exhausted after all retries.</exception>
        private async Task<IPooledClient> GetClientWithRetryAsync(DataverseClientOptions? clientOptions, CancellationToken cancellationToken)
        {
            // Attempts are 1-indexed for clearer logging
            for (int attempt = 1; attempt <= MaxPoolExhaustionRetries; attempt++)
            {
                try
                {
                    return await _connectionPool.GetClientAsync(options: clientOptions, cancellationToken: cancellationToken);
                }
                catch (PoolExhaustedException) when (attempt < MaxPoolExhaustionRetries)
                {
                    // Exponential backoff: 1s, 2s before attempts 2 and 3
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                    _logger.LogWarning(
                        "Connection pool exhausted, waiting for connection (attempt {Attempt}/{MaxRetries}, delay: {Delay}s)",
                        attempt, MaxPoolExhaustionRetries, delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken);
                }
                // On final attempt, PoolExhaustedException propagates to caller
            }

            // Unreachable: loop either returns a client or throws on final attempt
            throw new InvalidOperationException("Unexpected code path in connection pool retry logic");
        }

        /// <summary>
        /// Checks if an exception is a service protection throttle error and extracts the Retry-After duration.
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        /// <param name="retryAfter">The Retry-After duration if this is a throttle error.</param>
        /// <param name="errorCode">The service protection error code if this is a throttle error.</param>
        /// <returns>True if this is a service protection error.</returns>
        private bool TryGetThrottleInfo(Exception exception, out TimeSpan retryAfter, out int errorCode)
        {
            retryAfter = TimeSpan.Zero;
            errorCode = 0;

            // Check if this is a FaultException with OrganizationServiceFault
            if (exception is not FaultException<OrganizationServiceFault> faultEx)
            {
                return false;
            }

            var fault = faultEx.Detail;
            errorCode = fault.ErrorCode;

            // Check if this is a service protection error
            if (!ServiceProtectionException.IsServiceProtectionError(errorCode))
            {
                return false;
            }

            // Extract Retry-After from ErrorDetails
            if (fault.ErrorDetails != null &&
                fault.ErrorDetails.TryGetValue("Retry-After", out var retryAfterObj))
            {
                if (retryAfterObj is TimeSpan retryAfterSpan)
                {
                    retryAfter = retryAfterSpan;
                }
                else if (retryAfterObj is int retryAfterSeconds)
                {
                    retryAfter = TimeSpan.FromSeconds(retryAfterSeconds);
                }
                else if (retryAfterObj is double retryAfterDouble)
                {
                    retryAfter = TimeSpan.FromSeconds(retryAfterDouble);
                }
                else
                {
                    _logger.LogWarning(
                        "Unexpected Retry-After type: {Type}. Using fallback.",
                        retryAfterObj?.GetType().Name ?? "null");
                    retryAfter = FallbackRetryAfter;
                }
            }
            else
            {
                _logger.LogWarning(
                    "Service protection error without Retry-After. ErrorCode: {ErrorCode}. Using fallback: {Fallback}s",
                    errorCode, FallbackRetryAfter.TotalSeconds);
                retryAfter = FallbackRetryAfter;
            }

            return true;
        }

        /// <summary>
        /// Checks if an exception indicates a connection/network failure.
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        /// <returns>True if this is a connection failure.</returns>
        private static bool IsConnectionFailure(Exception exception)
        {
            return AuthenticationErrorDetector.IsTokenFailure(exception) || // the sign-in service did not answer
                   exception is HttpRequestException ||
                   exception is SocketException ||
                   exception is DataverseConnectionException ||
                   exception.InnerException is SocketException ||
                   exception.InnerException is HttpRequestException;
        }

        private static bool IsFinalSignInFailure(Exception exception)
        {
            if (InteractiveSignInGuard.IsFinalSignInFailure(exception)) return true;
            for (Exception? cause = exception; cause != null; cause = cause.InnerException)
                if (cause is MsalClientException { ErrorCode: MsalError.AuthenticationCanceledError }) return true;
            return false;
        }

        /// <summary>
        /// Extracts the connection name from an exception when the client is null.
        /// This handles the case where connection creation itself failed.
        /// </summary>
        /// <param name="exception">The exception to extract from.</param>
        /// <param name="fallback">The fallback value if connection name cannot be extracted.</param>
        /// <returns>The connection name or fallback.</returns>
        private static string GetConnectionNameFromException(Exception exception, string fallback)
        {
            if (exception is DataverseConnectionException dce && !string.IsNullOrEmpty(dce.ConnectionName))
            {
                return dce.ConnectionName;
            }

            return fallback;
        }

        /// <summary>
        /// Checks if an exception is a bulk operation infrastructure race condition error.
        /// This happens when parallel bulk operations hit a table before Dataverse has fully
        /// created the internal TVP types and stored procedures, or when schema changes occur.
        /// SQL Error 3732: Cannot drop type because it is being referenced by another object.
        /// SQL Error 2766: The definition for user-defined data type has changed.
        /// SQL Error 2812: Could not find stored procedure (bulk operation proc not yet created).
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        /// <returns>True if this is a bulk operation infrastructure race condition error.</returns>
        private static bool IsBulkInfrastructureRaceConditionError(Exception exception)
        {
            if (exception is not FaultException<OrganizationServiceFault> faultEx)
            {
                return false;
            }

            var fault = faultEx.Detail;

            // Check for the generic SQL error wrapper code
            if (fault.ErrorCode != SqlErrorCode)
            {
                return false;
            }

            // Check the message for bulk operation infrastructure SQL errors:
            // - 3732: Cannot drop type (TVP in use by another operation)
            // - 2766: Type definition has changed (TVP modified during operation)
            // - 2812: Could not find stored procedure (bulk proc not yet created)
            var message = fault.Message ?? string.Empty;
            return message.Contains("3732") || message.Contains("Cannot drop type") ||
                   message.Contains("2766") || message.Contains("definition for user-defined data type") ||
                   message.Contains("2812") || message.Contains("Could not find stored procedure");
        }

        /// <summary>
        /// Checks if an exception is a SQL deadlock error.
        /// SQL Error 1205: Transaction was deadlocked on resources with another process and has been chosen as the deadlock victim.
        /// These are transient errors that occur under high concurrency and should be retried.
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        /// <returns>True if this is a deadlock error.</returns>
        private static bool IsDeadlockError(Exception exception)
        {
            if (exception is not FaultException<OrganizationServiceFault> faultEx)
            {
                return false;
            }

            var fault = faultEx.Detail;

            // Check for the generic SQL error wrapper code (same as TVP)
            if (fault.ErrorCode != SqlErrorCode)
            {
                return false;
            }

            // Check the message for SQL error 1205 (deadlock)
            var message = fault.Message ?? string.Empty;
            return message.Contains("1205") || message.Contains("deadlock", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Logs a throttle error. The pool handles retry timing via GetClientAsync.
        /// PooledClient automatically records the throttle via callback.
        /// </summary>
        /// <param name="connectionName">The name of the connection that was throttled.</param>
        /// <param name="retryAfter">The Retry-After duration.</param>
        /// <param name="errorCode">The service protection error code.</param>
        private void LogThrottle(string connectionName, TimeSpan retryAfter, int errorCode)
        {
            // Note: PooledClient already recorded this throttle via callback.
            // We just log for visibility - pool handles waiting via GetClientAsync.
            _logger.LogWarning(
                "Service protection limit hit. Connection: {Connection}, ErrorCode: {ErrorCode}, " +
                "RetryAfter: {RetryAfter}. Pool will wait for non-throttled connection.",
                connectionName, errorCode, retryAfter);
        }

        /// <summary>
        /// Executes a batch operation with throttle detection, connection health management, and intelligent retry.
        /// Service protection errors retry indefinitely - the pool handles waiting for non-throttled connections.
        /// On auth/connection failure, marks the connection as invalid and retries with a new connection.
        /// </summary>
        private async Task<BulkOperationResult> ExecuteBatchWithThrottleHandlingAsync<T>(
            string operationName,
            string entityLogicalName,
            List<T> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            IProgress<ProgressSnapshot>? progress,
            BatchRun run,
            Func<IPooledClient, List<T>, CancellationToken, Task<BulkOperationResult>> executeBatch,
            CancellationToken cancellationToken,
            Action<FaultException<OrganizationServiceFault>>? refused = null)
        {
            // Per-category retry counters. Prior implementation used a single shared counter,
            // which caused throttle retries to consume the budget that auth/connection/deadlock
            // retries should have had. On long imports, the first transient auth or deadlock
            // blip after repeated throttles would fail immediately and collapse the entire run.
            // Each category now has its own independent budget and exponential-backoff basis.
            // Throttle retries are infinite (service protection is transient and pool-managed),
            // so no counter is kept for that category.
            var authAttempts = 0;
            var connectionAttempts = 0;
            var infraRaceAttempts = 0;
            var deadlockAttempts = 0;
            var poolExhaustionAttempts = 0;
            var maxRetries = _options.Pool.MaxConnectionRetries;
            var mayHaveRun = false;
            var pause = TimeSpan.Zero; // before the next attempt

            // Loop indefinitely for service protection errors - only CancellationToken stops us.
            // Other transient errors (auth, connection, TVP, deadlock) have finite retry limits.
            while (true)
            {
                IPooledClient? client = null;
                string connectionName = "unknown";
                var dispatched = false;

                try
                {
                    // Waited for here, so that a cancellation while waiting is counted below like any other before a request.
                    if (pause > TimeSpan.Zero) await Task.Delay(pause, run.Waiting);
                    pause = TimeSpan.Zero;

                    if (run.Stopped && !mayHaveRun) return NotSent();

                    client = await GetClientWithRetryAsync(clientOptions, run.Waiting);
                    connectionName = client.ConnectionName;

                    // PRE-FLIGHT GUARD: Don't execute if connection is known to be throttled.
                    // This prevents the "in-flight avalanche" where 80 requests hit a throttled
                    // connection simultaneously because they were all dispatched before the first
                    // throttle error returned. Each additional throttle error extends Retry-After.
                    var preFlightAttempts = 0;
                    while (_throttleTracker.IsThrottled(connectionName))
                    {
                        preFlightAttempts++;

                        if (preFlightAttempts > MaxPreFlightAttempts)
                        {
                            // Safety valve: if we've tried many times and still getting throttled
                            // connections, proceed anyway and let the throttle handler deal with it.
                            _logger.LogWarning(
                                "Pre-flight guard: Exceeded {MaxAttempts} attempts, proceeding with throttled connection {Connection}",
                                MaxPreFlightAttempts, connectionName);
                            break;
                        }

                        _logger.LogDebug(
                            "Pre-flight guard: Connection {Connection} is throttled (attempt {Attempt}/{Max}). Returning to pool for different connection.",
                            connectionName, preFlightAttempts, MaxPreFlightAttempts);

                        // Dispose this client and get a different one.
                        // The pool will prefer non-throttled connections, and will wait if all are throttled.
                        await client.DisposeAsync();
                        client = null;

                        client = await GetClientWithRetryAsync(clientOptions, run.Waiting);
                        connectionName = client.ConnectionName;
                    }

                    // Another batch can have failed while this one waited for its connection.
                    if (run.Stopped && !mayHaveRun) return NotSent();

                    // Only this attempt can distinguish preflight from a dispatched write.
                    cancellationToken.ThrowIfCancellationRequested();
                    dispatched = true;
                    var result = await executeBatch(client, batch, cancellationToken);

                    // Record successful batch execution for adaptive parallelism recovery
                    ThrottleManager?.RecordSuccess();

                    return result;
                }
                catch (Exception ex) when (TryGetThrottleInfo(ex, out var retryAfter, out var errorCode))
                {
                    // Service protection is transient - always retry, never fail.
                    // PooledClient already recorded the throttle via callback.
                    // GetClientAsync will wait for a non-throttled connection.
                    LogThrottle(connectionName, retryAfter, errorCode);

                    // Adaptively reduce parallelism when throttled
                    ThrottleManager?.RecordThrottle();

                    // Continue to next iteration - pool handles the waiting
                }
                // Throttle handling above requires a server fault. Classify uncertain delivery
                // before either authentication heuristics or connection retries can resend a write.
                // Deletes follow the same rule as creates, updates and upserts.
                catch (Exception ex) when (dispatched && WriteTransport.IsUnconfirmed(ex))
                {
                    return AllUnconfirmed(batch, cancelled: cancellationToken.IsCancellationRequested);
                }
                catch (Exception ex) when (AuthenticationErrorDetector.IsAuthenticationFailure(ex))
                {
                    authAttempts++;

                    // Extract connection name from exception if client is null
                    var failedConnection = client?.ConnectionName
                        ?? GetConnectionNameFromException(ex, connectionName);

                    _logger.LogWarning(
                        "Authentication failure on connection {Connection}. " +
                        "Marking invalid and retrying. Attempt: {Attempt}/{MaxRetries}. Error: {Error}",
                        failedConnection, authAttempts, maxRetries, ex.Message);

                    // Mark connection as invalid - it won't be returned to pool
                    client?.MarkInvalid($"Auth failure: {ex.Message}");

                    // Record the failure for statistics
                    _connectionPool.RecordAuthFailure();

                    // If this is a token failure (not just a permission issue), invalidate the seed.
                    // This ensures the next connection gets a fresh authentication context.
                    // A sign-in that the user cancelled or PPDS refused is not tried again: it could open a browser each time.
                    var final = IsFinalSignInFailure(ex);
                    if (!final && AuthenticationErrorDetector.RequiresReauthentication(ex))
                    {
                        _connectionPool.InvalidateSeed(failedConnection);
                    }

                    // HTTP 401 and 403 and a rejected token turn the request away before it runs. A server fault can come
                    // later, and only on a standard table is it certain that nothing of the batch was written.
                    if (dispatched && ServerAnswer(ex) is { } answer)
                    {
                        // Reading the kind of table needs a connection of its own.
                        if (client != null) await client.DisposeAsync();
                        client = null;
                        if (options.ElasticTable || !await IsStandardTableAsync(entityLogicalName, clientOptions, cancellationToken))
                        {
                            return AllUnconfirmed(batch, answer is FaultException<OrganizationServiceFault> fault
                                ? FormatCleanFaultMessage(fault) : answer.Message);
                        }
                    }

                    if (final || authAttempts >= maxRetries)
                    {
                        // An earlier attempt of this batch reached Dataverse, so it cannot be counted as not sent.
                        if (mayHaveRun) return AllUnconfirmed(batch);

                        throw new DataverseConnectionException(
                            failedConnection,
                            ex is DataverseAuthenticationException
                                ? $"Authentication failure after {authAttempts} attempt(s). {ex.Message}"
                                : $"Authentication failure after {authAttempts} attempt(s)",
                            ex);
                    }

                    // Continue to next iteration to retry with new connection
                }
                catch (Exception ex) when (IsConnectionFailure(ex))
                {
                    connectionAttempts++;

                    // Extract connection name from exception if client is null (connection creation failed)
                    var failedConnection = client?.ConnectionName
                        ?? GetConnectionNameFromException(ex, connectionName);

                    _logger.LogWarning(
                        "Connection failure on {Connection}. " +
                        "Marking invalid and retrying. Attempt: {Attempt}/{MaxRetries}. Error: {Error}",
                        failedConnection, connectionAttempts, maxRetries, ex.Message);

                    // Mark connection as invalid (only if we have a client instance)
                    client?.MarkInvalid($"Connection failure: {ex.Message}");

                    // Record the failure for statistics
                    _connectionPool.RecordConnectionFailure();

                    if (connectionAttempts >= maxRetries)
                    {
                        if (mayHaveRun) return AllUnconfirmed(batch);

                        throw new DataverseConnectionException(
                            failedConnection,
                            $"Connection failure after {connectionAttempts} attempts" +
                                (AuthenticationErrorDetector.IsTokenFailure(ex) ? $". {AuthenticationErrorDetector.GetUserMessage(ex)}" : ""),
                            ex);
                    }

                    // A busy sign-in service needs a moment. Another connection asks the same one.
                    if (AuthenticationErrorDetector.IsTokenFailure(ex))
                        pause = TimeSpan.FromMilliseconds(500 * Math.Pow(2, connectionAttempts - 1));

                    // Continue to next iteration to retry with new connection
                }
                catch (Exception ex) when (IsBulkInfrastructureRaceConditionError(ex))
                {
                    infraRaceAttempts++;
                    mayHaveRun |= dispatched;

                    // Exponential backoff: 500ms, 1s, 2s - against this category's own counter
                    var delay = TimeSpan.FromMilliseconds(500 * Math.Pow(2, infraRaceAttempts - 1));

                    _logger.LogWarning(
                        "Bulk operation infrastructure race condition detected for {Entity}. " +
                        "This is transient on new tables. Retrying in {Delay}ms. Attempt: {Attempt}/{MaxRetries}",
                        entityLogicalName, delay.TotalMilliseconds, infraRaceAttempts, MaxBulkInfrastructureRetries);

                    if (infraRaceAttempts >= MaxBulkInfrastructureRetries)
                    {
                        _logger.LogError(
                            "Bulk operation infrastructure error persisted after {MaxRetries} retries for {Entity}. " +
                            "This may indicate a schema issue or concurrent schema modification.",
                            MaxBulkInfrastructureRetries, entityLogicalName);
                        throw;
                    }

                    pause = delay;

                    // Continue to next iteration to retry
                }
                catch (Exception ex) when (IsDeadlockError(ex))
                {
                    deadlockAttempts++;
                    mayHaveRun |= dispatched;

                    // Exponential backoff: 500ms, 1s, 2s - against this category's own counter
                    var delay = TimeSpan.FromMilliseconds(500 * Math.Pow(2, deadlockAttempts - 1));

                    _logger.LogWarning(
                        "SQL deadlock detected for {Entity}. " +
                        "This is transient under high concurrency. Retrying in {Delay}ms. Attempt: {Attempt}/{MaxDeadlockRetries}",
                        entityLogicalName, delay.TotalMilliseconds, deadlockAttempts, MaxDeadlockRetries);

                    if (deadlockAttempts >= MaxDeadlockRetries)
                    {
                        _logger.LogError(
                            "SQL deadlock persisted after {MaxRetries} retries for {Entity}. " +
                            "Consider reducing parallelism or batch size.",
                            MaxDeadlockRetries, entityLogicalName);
                        throw;
                    }

                    pause = delay;

                    // Continue to next iteration to retry
                }
                catch (PoolExhaustedException ex)
                {
                    poolExhaustionAttempts++;

                    // Pool exhaustion is ALWAYS transient - connections will free up as batches complete.
                    // Retry indefinitely with exponential backoff (same pattern as throttling).
                    // Only cancellation token can stop this - pool exhaustion should never cause data loss.
                    var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, poolExhaustionAttempts - 1), 32)); // Cap at 32s

                    _logger.LogWarning(
                        "Pool exhausted for {Entity} (attempt {Attempt}). " +
                        "Waiting {Delay}s for connections to free. Active: {Active}/{MaxPool}",
                        entityLogicalName, poolExhaustionAttempts, delay.TotalSeconds,
                        ex.ActiveConnections, ex.MaxPoolSize);

                    pause = delay;

                    // Continue to next iteration of while(true) loop - pool will eventually have capacity
                }
                catch (OperationCanceledException) when (!dispatched)
                {
                    // An earlier attempt was answered with a fault that does not say whether the table kept a part of it.
                    if (mayHaveRun) return AllUnconfirmed(batch, cancelled: cancellationToken.IsCancellationRequested);

                    // Cancellation while waiting for the client is known to precede dispatch.
                    return new BulkOperationResult
                    {
                        NotAttemptedCount = batch.Count,
                        WasCancelled = cancellationToken.IsCancellationRequested
                    };
                }
                catch (Exception ex)
                {
                    // Partial-result consumers receive the acquisition error separately from completed batches.
                    if (!dispatched && GetPartialResultProgress(progress) != null) throw;

                    // Non-retryable error - convert to failure result
                    // For FaultException, log a clean single-line message to avoid duplication
                    // from ToString() which includes nested FaultDetail with repeated message.
                    // Full exception details available at Debug level for troubleshooting.
                    if (dispatched && refused != null && ex is FaultException<OrganizationServiceFault> refusal)
                    {
                        // The caller decides what the refusal means, and logs it.
                        refused(refusal);
                    }
                    else if (ex is FaultException<OrganizationServiceFault> faultEx)
                    {
                        var cleanMessage = FormatCleanFaultMessage(faultEx);
                        _logger.LogError("{Operation} batch failed. Entity: {Entity}, BatchSize: {BatchSize}. {Error}",
                            operationName, entityLogicalName, batch.Count, cleanMessage);
                        _logger.LogDebug(ex, "{Operation} full exception details for debugging.", operationName);
                    }
                    else
                    {
                        _logger.LogError(ex, "{Operation} batch failed with non-retryable error. Entity: {Entity}, BatchSize: {BatchSize}",
                            operationName, entityLogicalName, batch.Count);
                    }

                    // Create appropriate failure result based on batch type
                    if (batch is List<Entity> entityBatch)
                    {
                        // These are submitted targets of one failed request. Their input
                        // positions are not server-provided fault indices.
                        var sharedUpdate = dispatched && operationName == "UpdateMultiple" && !options.ElasticTable &&
                            entityBatch.Count > 1 && ex is FaultException<OrganizationServiceFault>;
                        var sharedTargets = sharedUpdate
                            ? entityBatch.Where(e => e.Id != Guid.Empty &&
                                string.Equals(e.LogicalName, entityLogicalName, StringComparison.OrdinalIgnoreCase))
                                .GroupBy(e => e.Id).ToFrozenDictionary(group => group.Key, group => group.Count())
                            : null;
                        return CreateFailureResultForEntities(entityBatch, ex, sharedTargets);
                    }
                    else if (batch is List<Guid> idBatch)
                    {
                        return CreateFailureResultForIds(idBatch, ex);
                    }
                    else
                    {
                        // Unknown batch type - rethrow
                        throw;
                    }
                }
                finally
                {
                    if (client != null)
                    {
                        await client.DisposeAsync();
                    }
                }
            }

            // Unreachable: loop only exits via return (success/failure result),
            // throw (non-retryable error), or cancellation (throws OperationCanceledException)

            BulkOperationResult NotSent() => new() { NotAttemptedCount = batch.Count };
        }

        /// <summary>
        /// What the batches of one call share: with <see cref="BulkOperationOptions.ContinueOnError"/> off, no batch is sent
        /// after one has failed, was left unconfirmed or did not run to its end, nor once the caller asks for a stop
        /// (<see cref="BulkOperationOptions.StopRequested"/>). A batch that ends with an exception, as when the sign-in is
        /// lost, stops the others in every case. Batches already sent finish (#2103, #2403, #2395).
        /// </summary>
        private sealed class BatchRun(BulkOperationOptions options, CancellationToken cancellationToken) : IDisposable
        {
            private readonly bool _stopOnFailure = !options.ContinueOnError;
            private readonly CancellationTokenSource _waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            private volatile bool _stopped;

            /// <summary>For what a batch waits for before its request. <see cref="StopAsync"/> cancels it, so it does not
            /// say that the caller cancelled, and a request must not be sent with it.</summary>
            public CancellationToken Waiting => _waiting.Token;

            public bool Stopped => _stopped || options.StopRequested?.Invoke() == true;

            public void Record(BulkOperationResult result)
            {
                if (_stopOnFailure && !result.IsSuccess) _stopped = true;
            }

            public Task StopAsync()
            {
                _stopped = true;
                return _waiting.CancelAsync();
            }

            public void Dispose() => _waiting.Dispose();
        }

        /// <summary>
        /// Executes a batch of creates, updates or upserts. When Dataverse refuses the batch because of some of its records and
        /// the caller wants to continue on error, sends the records again as single writes, so that only the refused ones fail
        /// and each error belongs to its own record (#2356).
        /// </summary>
        /// <remarks>
        /// Sending a record again is safe only when nothing of the batch was written. That is certain when Dataverse answered
        /// with a fault and the table is a standard one: there, one bulk request is one transaction. An elastic or virtual
        /// table can keep a part of it, and a request without an answer may have been applied, so neither is sent again.
        /// The second request is not one transaction: see <see cref="ExecuteSingleWritesCoreAsync"/>.
        /// <para>
        /// Some tables, such as team, have no bulk message at all. With
        /// <see cref="BulkOperationOptions.SingleWritesWithoutBulkMessage"/> their records are written one at a time too, also
        /// when the caller wants to stop at the first error, and later batches are not sent as bulk requests first (#2606).
        /// </para>
        /// </remarks>
        private async Task<BulkOperationResult> ExecuteBatchOrItsRecordsAsync(
            string operationName,
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            IProgress<ProgressSnapshot>? progress,
            BatchRun run,
            Func<IPooledClient, List<Entity>, CancellationToken, Task<BulkOperationResult>> executeBatch,
            Func<Entity, OrganizationRequest> singleWrite,
            CancellationToken cancellationToken)
        {
            Task<BulkOperationResult> WriteSinglyAsync() => ExecuteBatchWithThrottleHandlingAsync(
                operationName + " (single writes)", entityLogicalName, batch, options, clientOptions, progress, run,
                (client, records, ct) => ExecuteSingleWritesCoreAsync(client, records, options, singleWrite, ct),
                cancellationToken);

            var message = (operationName, entityLogicalName.ToLowerInvariant());
            if (options.SingleWritesWithoutBulkMessage && _withoutBulkMessage.ContainsKey(message))
            {
                return await WriteSinglyAsync();
            }

            FaultException<OrganizationServiceFault>? refusal = null;
            var result = await ExecuteBatchWithThrottleHandlingAsync(
                operationName, entityLogicalName, batch, options, clientOptions, progress, run, executeBatch, cancellationToken,
                fault => refusal = fault);
            if (refusal == null)
            {
                return result;
            }

            if (options.SingleWritesWithoutBulkMessage && !options.ElasticTable &&
                BulkMessageRefusal.IsMissingMessage(refusal.Detail?.Message ?? refusal.Message))
            {
                if (_withoutBulkMessage.TryAdd(message, true))
                {
                    _logger.LogWarning("{Entity} does not take {Operation} requests. Its records are written one at a time.",
                        entityLogicalName, operationName);
                }

                return await WriteSinglyAsync();
            }

            // The only record of a batch owns its error.
            if (batch.Count > 1 && options.ContinueOnError && !options.ElasticTable &&
                await IsStandardTableAsync(entityLogicalName, clientOptions, cancellationToken))
            {
                _logger.LogWarning(
                    "{Operation} batch refused, nothing of it was written. Sending its records one at a time. Entity: {Entity}, BatchSize: {BatchSize}. {Error}",
                    operationName, entityLogicalName, batch.Count, FormatCleanFaultMessage(refusal));
                return await WriteSinglyAsync();
            }

            _logger.LogError("{Operation} batch failed. Entity: {Entity}, BatchSize: {BatchSize}. {Error}",
                operationName, entityLogicalName, batch.Count, FormatCleanFaultMessage(refusal));
            _logger.LogDebug(refusal, "{Operation} full exception details for debugging.", operationName);
            return batch.Count > 1 ? WithRefusedBatch(result, batch, refusal) : result;
        }

        /// <summary>
        /// Marks the errors of a batch that was refused as a whole, so that no record is taken for its cause. Whether nothing
        /// was written is left open here: see <see cref="WithNothingWrittenAsync"/>.
        /// </summary>
        private static BulkOperationResult WithRefusedBatch(
            BulkOperationResult result, List<Entity> batch, FaultException<OrganizationServiceFault> refusal)
        {
            var ids = MissingIds(GetExceptionMessage(refusal));
            return result with
            {
                Errors = result.Errors.Select(error => At(error, error.Index, new RefusedBatch(batch.Count, NothingWritten: false,
                    ids.Contains(batch[error.Index].Id) ||
                    batch[error.Index].Attributes.Values.Any(value => value is EntityReference lookup && ids.Contains(lookup.Id))))).ToList()
            };
        }

        /// <summary>
        /// Says for the refused batches of a run that stopped at a failure whether nothing of them was written. The type of the
        /// table is read only after the last batch: read earlier, it would hold back the stop, and other batches would be sent.
        /// </summary>
        private async Task<BulkOperationResult> WithNothingWrittenAsync(
            BulkOperationResult result, string entityLogicalName, BulkOperationOptions options,
            DataverseClientOptions? clientOptions, CancellationToken cancellationToken)
        {
            if (options.ContinueOnError || options.ElasticTable || result.Errors.All(error => error.RefusedBatch == null) ||
                !await IsStandardTableAsync(entityLogicalName, clientOptions, cancellationToken))
            {
                return result;
            }

            return result with
            {
                Errors = result.Errors.Select(error => error.RefusedBatch is { } refused
                    ? At(error, error.Index, refused with { NothingWritten = true })
                    : error).ToList()
            };
        }

        /// <summary>
        /// Whether Dataverse says that the table is a standard one. False when that cannot be read: then a batch is not sent again.
        /// </summary>
        private async Task<bool> IsStandardTableAsync(
            string entityLogicalName, DataverseClientOptions? clientOptions, CancellationToken cancellationToken)
        {
            if (_standardTables.TryGetValue(entityLogicalName, out var known))
            {
                return known;
            }

            try
            {
                await using var client = await GetClientWithRetryAsync(clientOptions, cancellationToken);
                var response = (RetrieveEntityResponse)await client.ExecuteAsync(
                    new RetrieveEntityRequest { LogicalName = entityLogicalName, EntityFilters = EntityFilters.Entity }, cancellationToken);
                return _standardTables[entityLogicalName] = response.EntityMetadata.TableType == nameof(TableTypeCode.Standard);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not read whether {Entity} is a standard table: {Error}", entityLogicalName, GetExceptionMessage(ex));
                return false;
            }
        }

        /// <summary>Writes each record by its own request, all in one ExecuteMultiple, and takes each record's own answer.</summary>
        /// <remarks>
        /// Each record is its own transaction. When the server faults the request as a whole, the records before the fault may
        /// be written, so all of them are unconfirmed and none may reach the caller's sign-in, deadlock or other retries,
        /// which would send them again. Only a throttled request is sent again, as everywhere in this class. That takes it
        /// that Dataverse refuses such a request before it runs any part of it, which its documentation does not say.
        /// </remarks>
        private async Task<BulkOperationResult> ExecuteSingleWritesCoreAsync(
            IPooledClient client,
            List<Entity> records,
            BulkOperationOptions options,
            Func<Entity, OrganizationRequest> singleWrite,
            CancellationToken cancellationToken)
        {
            var request = new ExecuteMultipleRequest
            {
                Requests = new OrganizationRequestCollection(),
                Settings = new ExecuteMultipleSettings { ContinueOnError = options.ContinueOnError, ReturnResponses = true }
            };
            foreach (var record in records)
            {
                var write = singleWrite(record);
                ApplyBypassOptions(write, options);
                request.Requests.Add(write);
            }

            var (response, unconfirmed) = await SendSeparateWritesAsync(
                client, request, records.Select(record => record.Id).ToList(), cancellationToken);
            if (response == null) return unconfirmed!;

            var answers = response.Responses.ToDictionary(answer => answer.RequestIndex);

            var errors = new List<BulkOperationError>();
            var createdIds = new List<Guid>();
            int? created = null, updated = null;
            var notAttempted = 0;
            var stoppedAtFault = false;
            for (var i = 0; i < records.Count; i++)
            {
                if (!answers.TryGetValue(i, out var answer))
                {
                    // Only an earlier fault that stops the request proves that a missing answer means no write.
                    if (stoppedAtFault)
                        notAttempted++;
                    else
                        errors.Add(UnconfirmedWrite(i, records[i].Id));
                }
                else if (answer.Fault != null)
                {
                    stoppedAtFault = !options.ContinueOnError;
                    errors.Add(RefusedWrite(records, i, answer.Fault));
                }
                else if (answer.Response is CreateResponse create)
                {
                    createdIds.Add(create.id);
                }
                else if (answer.Response is UpsertResponse upsert)
                {
                    created = (created ?? 0) + (upsert.RecordCreated ? 1 : 0);
                    updated = (updated ?? 0) + (upsert.RecordCreated ? 0 : 1);
                }
            }

            return new BulkOperationResult
            {
                SuccessCount = records.Count - errors.Count - notAttempted,
                FailureCount = errors.Count,
                NotAttemptedCount = notAttempted,
                Errors = errors,
                CreatedIds = createdIds.Count > 0 ? createdIds : null,
                CreatedCount = created,
                UpdatedCount = updated
            };
        }

        /// <summary>
        /// Sends writes that Dataverse runs one by one, each in its own transaction. When the server fails the request as a
        /// whole, some of them may have been applied: then there is no response, but a result with all of them as unconfirmed,
        /// so that no caller retries them. Only a throttled request is left to the caller's retry.
        /// </summary>
        private async Task<(ExecuteMultipleResponse? Response, BulkOperationResult? Unconfirmed)> SendSeparateWritesAsync(
            IPooledClient client, ExecuteMultipleRequest request, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
        {
            try
            {
                return ((ExecuteMultipleResponse)await client.ExecuteAsync(request, cancellationToken), null);
            }
            catch (Exception ex) when (ServerAnswer(ex) is { } known && !TryGetThrottleInfo(known, out _, out _))
            {
                var answered = ServerAnswer(ex)!;
                var answer = answered is FaultException<OrganizationServiceFault> fault ? FormatCleanFaultMessage(fault) : answered.Message;
                _logger.LogError(
                    "A request with separate writes failed as a whole, so it is not known which were applied. BatchSize: {BatchSize}. {Error}",
                    ids.Count, answer);
                return (null, AllUnconfirmed(ids, answer));
            }
        }

        /// <summary>The result of a batch of which it is not known what was written.</summary>
        private static BulkOperationResult AllUnconfirmed<T>(IReadOnlyCollection<T> batch, string? serverAnswer = null, bool cancelled = false) => new()
        {
            FailureCount = batch.Count,
            WasCancelled = cancelled,
            Errors = batch.Select((record, index) => UnconfirmedWrite(index, record switch
            {
                Entity entity => entity.Id,
                Guid id => id,
                _ => Guid.Empty
            }, serverAnswer)).ToList()
        };

        /// <summary>The server's fault, also when the pooled client handed it on as a sign-in failure; null for any other exception.</summary>
        private static FaultException? ServerAnswer(Exception ex) =>
            ex as FaultException ?? (ex as DataverseAuthenticationException)?.InnerException as FaultException;

        private static BulkOperationError RefusedWrite(List<Entity> records, int index, OrganizationServiceFault fault)
        {
            var record = records[index];
            var message = fault.Message ?? string.Empty;
            var fieldName = TryExtractFieldName(message);
            // The record was alone in its write, so no other record of the batch can be the cause.
            var diagnostics = AnalyzeBatchFailure([record], new FaultException<OrganizationServiceFault>(fault, new FaultReason(message)))
                .Select(diagnostic => new BatchFailureDiagnostic
                {
                    RecordId = diagnostic.RecordId,
                    RecordIndex = index,
                    FieldName = diagnostic.FieldName,
                    ReferencedId = diagnostic.ReferencedId,
                    ReferencedEntityName = diagnostic.ReferencedEntityName,
                    Pattern = diagnostic.Pattern,
                    Suggestion = diagnostic.Suggestion
                }).ToList();
            return new BulkOperationError
            {
                Index = index,
                RecordId = record.Id != Guid.Empty ? record.Id : null,
                ErrorCode = fault.ErrorCode,
                Message = message,
                FieldName = fieldName,
                FieldValueDescription = DescribeFieldValue(record, fieldName),
                Diagnostics = diagnostics.Count > 0 ? diagnostics : null
            };
        }

        private static BulkOperationError UnconfirmedWrite(int index, Guid id, string? serverAnswer = null) => new()
        {
            Index = index,
            RecordId = id == Guid.Empty ? null : id,
            ErrorCode = -1,
            IsUnconfirmed = true,
            Message = "Write outcome unconfirmed. Verify the target before retrying."
                + (serverAnswer == null ? string.Empty : $" Dataverse answered: {serverAnswer}")
        };

        private Task<BulkOperationResult> ExecuteCreateMultipleBatchAsync(
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            IProgress<ProgressSnapshot>? progress,
            BatchRun run,
            CancellationToken cancellationToken)
        {
            return ExecuteBatchOrItsRecordsAsync(
                "CreateMultiple",
                entityLogicalName,
                batch,
                options,
                clientOptions,
                progress,
                run,
                (client, b, ct) => ExecuteCreateMultipleCoreAsync(client, entityLogicalName, b, options, ct),
                record => new CreateRequest { Target = record },
                cancellationToken);
        }

        private async Task<BulkOperationResult> ExecuteCreateMultipleCoreAsync(
            IPooledClient client,
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            CancellationToken cancellationToken)
        {
            _logger.LogDebug("Executing CreateMultiple batch. Entity: {Entity}, BatchSize: {BatchSize}, Connection: {Connection}",
                entityLogicalName, batch.Count, client.DisplayName);

            var targets = new EntityCollection(batch) { EntityName = entityLogicalName };
            var request = new CreateMultipleRequest { Targets = targets };

            ApplyBypassOptions(request, options);

            try
            {
                var response = (CreateMultipleResponse)await client.ExecuteAsync(request, cancellationToken);

                _logger.LogDebug("CreateMultiple batch completed. Entity: {Entity}, Created: {Created}",
                    entityLogicalName, response.Ids.Length);

                return new BulkOperationResult
                {
                    SuccessCount = response.Ids.Length,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>(),
                    Duration = TimeSpan.Zero,
                    CreatedIds = response.Ids
                };
            }
            catch (Exception ex) when (options.ElasticTable && TryExtractBulkApiErrors(ex, batch, out var errors, out var successCount))
            {
                // Elastic tables support partial success - this is expected behavior, not an error
                return new BulkOperationResult
                {
                    SuccessCount = successCount,
                    FailureCount = errors.Count,
                    Errors = errors,
                    Duration = TimeSpan.Zero
                };
            }
            // All other errors propagate to wrapper for retry or failure handling
        }

        private Task<BulkOperationResult> ExecuteUpdateMultipleBatchAsync(
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            IProgress<ProgressSnapshot>? progress,
            BatchRun run,
            CancellationToken cancellationToken)
        {
            return ExecuteBatchOrItsRecordsAsync(
                "UpdateMultiple",
                entityLogicalName,
                batch,
                options,
                clientOptions,
                progress,
                run,
                (client, b, ct) => ExecuteUpdateMultipleCoreAsync(client, entityLogicalName, b, options, ct),
                record => new UpdateRequest { Target = record },
                cancellationToken);
        }

        private async Task<BulkOperationResult> ExecuteUpdateMultipleCoreAsync(
            IPooledClient client,
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            CancellationToken cancellationToken)
        {
            _logger.LogDebug("Executing UpdateMultiple batch. Entity: {Entity}, BatchSize: {BatchSize}, Connection: {Connection}",
                entityLogicalName, batch.Count, client.DisplayName);

            var targets = new EntityCollection(batch) { EntityName = entityLogicalName };
            var request = new UpdateMultipleRequest { Targets = targets };

            ApplyBypassOptions(request, options);

            try
            {
                await client.ExecuteAsync(request, cancellationToken);

                _logger.LogDebug("UpdateMultiple batch completed. Entity: {Entity}, Updated: {Updated}",
                    entityLogicalName, batch.Count);

                return new BulkOperationResult
                {
                    SuccessCount = batch.Count,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>(),
                    Duration = TimeSpan.Zero
                };
            }
            catch (Exception ex) when (options.ElasticTable && TryExtractBulkApiErrors(ex, batch, out var errors, out var successCount))
            {
                // Elastic tables support partial success - this is expected behavior, not an error
                return new BulkOperationResult
                {
                    SuccessCount = successCount,
                    FailureCount = errors.Count,
                    Errors = errors,
                    Duration = TimeSpan.Zero
                };
            }
            // All other errors propagate to wrapper for retry or failure handling
        }

        private Task<BulkOperationResult> ExecuteUpsertMultipleBatchAsync(
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            IProgress<ProgressSnapshot>? progress,
            BatchRun run,
            CancellationToken cancellationToken)
        {
            return ExecuteBatchOrItsRecordsAsync(
                "UpsertMultiple",
                entityLogicalName,
                batch,
                options,
                clientOptions,
                progress,
                run,
                (client, b, ct) => ExecuteUpsertMultipleCoreAsync(client, entityLogicalName, b, options, ct),
                record => new UpsertRequest { Target = record },
                cancellationToken);
        }

        private async Task<BulkOperationResult> ExecuteUpsertMultipleCoreAsync(
            IPooledClient client,
            string entityLogicalName,
            List<Entity> batch,
            BulkOperationOptions options,
            CancellationToken cancellationToken)
        {
            _logger.LogDebug("Executing UpsertMultiple batch. Entity: {Entity}, BatchSize: {BatchSize}, Connection: {Connection}",
                entityLogicalName, batch.Count, client.DisplayName);

            var targets = new EntityCollection(batch) { EntityName = entityLogicalName };
            var request = new UpsertMultipleRequest { Targets = targets };

            ApplyBypassOptions(request, options);

            try
            {
                var response = (UpsertMultipleResponse)await client.ExecuteAsync(request, cancellationToken);

                // Count created vs updated from response results
                var createdCount = 0;
                var updatedCount = 0;

                if (response.Results != null)
                {
                    foreach (var upsertResponse in response.Results)
                    {
                        if (upsertResponse.RecordCreated)
                        {
                            createdCount++;
                        }
                        else
                        {
                            updatedCount++;
                        }
                    }
                }

                _logger.LogDebug("UpsertMultiple batch completed. Entity: {Entity}, Created: {Created}, Updated: {Updated}",
                    entityLogicalName, createdCount, updatedCount);

                return new BulkOperationResult
                {
                    SuccessCount = createdCount + updatedCount,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>(),
                    Duration = TimeSpan.Zero,
                    CreatedCount = createdCount,
                    UpdatedCount = updatedCount
                };
            }
            catch (Exception ex) when (options.ElasticTable && TryExtractBulkApiErrors(ex, batch, out var errors, out var successCount))
            {
                // Elastic tables support partial success - this is expected behavior, not an error
                // Note: Cannot determine created/updated split for partial failures
                return new BulkOperationResult
                {
                    SuccessCount = successCount,
                    FailureCount = errors.Count,
                    Errors = errors,
                    Duration = TimeSpan.Zero
                };
            }
            // All other errors propagate to wrapper for retry or failure handling
        }

        private Task<BulkOperationResult> ExecuteElasticDeleteBatchAsync(
            string entityLogicalName,
            List<Guid> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            BatchRun run,
            CancellationToken cancellationToken)
        {
            return ExecuteBatchWithThrottleHandlingAsync(
                "DeleteMultiple (elastic)",
                entityLogicalName,
                batch,
                options,
                clientOptions,
                progress: null,
                run,
                (client, b, ct) => ExecuteElasticDeleteCoreAsync(client, entityLogicalName, b, options, ct),
                cancellationToken);
        }

        private async Task<BulkOperationResult> ExecuteElasticDeleteCoreAsync(
            IPooledClient client,
            string entityLogicalName,
            List<Guid> batch,
            BulkOperationOptions options,
            CancellationToken cancellationToken)
        {
            _logger.LogDebug("Executing DeleteMultiple (elastic) batch. Entity: {Entity}, BatchSize: {BatchSize}, Connection: {Connection}",
                entityLogicalName, batch.Count, client.DisplayName);

            var entityReferences = batch
                .Select(id => new EntityReference(entityLogicalName, id))
                .ToList();

            var request = new OrganizationRequest("DeleteMultiple")
            {
                Parameters = { { "Targets", new EntityReferenceCollection(entityReferences) } }
            };

            ApplyBypassOptions(request, options);

            try
            {
                await client.ExecuteAsync(request, cancellationToken);

                return new BulkOperationResult
                {
                    SuccessCount = batch.Count,
                    FailureCount = 0,
                    Errors = Array.Empty<BulkOperationError>(),
                    Duration = TimeSpan.Zero
                };
            }
            catch (Exception ex) when (TryExtractBulkApiErrorsForDelete(ex, batch, out var errors, out var successCount))
            {
                // DeleteMultiple supports partial success - this is expected behavior, not an error
                return new BulkOperationResult
                {
                    SuccessCount = successCount,
                    FailureCount = errors.Count,
                    Errors = errors,
                    Duration = TimeSpan.Zero
                };
            }
            // All other errors propagate to wrapper for retry or failure handling
        }

        private Task<BulkOperationResult> ExecuteStandardDeleteBatchAsync(
            string entityLogicalName,
            List<Guid> batch,
            BulkOperationOptions options,
            DataverseClientOptions? clientOptions,
            BatchRun run,
            CancellationToken cancellationToken)
        {
            return ExecuteBatchWithThrottleHandlingAsync(
                "DeleteMultiple (standard)",
                entityLogicalName,
                batch,
                options,
                clientOptions,
                progress: null,
                run,
                (client, b, ct) => ExecuteStandardDeleteCoreAsync(client, entityLogicalName, b, options, ct),
                cancellationToken);
        }

        private async Task<BulkOperationResult> ExecuteStandardDeleteCoreAsync(
            IPooledClient client,
            string entityLogicalName,
            List<Guid> batch,
            BulkOperationOptions options,
            CancellationToken cancellationToken)
        {
            _logger.LogDebug("Executing DeleteMultiple (standard) batch. Entity: {Entity}, BatchSize: {BatchSize}, Connection: {Connection}",
                entityLogicalName, batch.Count, client.DisplayName);

            var executeMultiple = new ExecuteMultipleRequest
            {
                Requests = new OrganizationRequestCollection(),
                Settings = new ExecuteMultipleSettings
                {
                    ContinueOnError = options.ContinueOnError,
                    ReturnResponses = true
                }
            };

            foreach (var id in batch)
            {
                var deleteRequest = new DeleteRequest
                {
                    Target = new EntityReference(entityLogicalName, id)
                };

                ApplyBypassOptions(deleteRequest, options);
                executeMultiple.Requests.Add(deleteRequest);
            }

            var (response, unconfirmed) = await SendSeparateWritesAsync(client, executeMultiple, batch, cancellationToken);
            if (response == null) return unconfirmed!;

            var errors = new List<BulkOperationError>();
            var successCount = 0;
            var notAttemptedCount = 0;
            var stoppedAtFault = false;

            for (int i = 0; i < batch.Count; i++)
            {
                var itemResponse = response.Responses.FirstOrDefault(r => r.RequestIndex == i);

                if (itemResponse == null)
                {
                    // Only an earlier stop-on-error fault proves that a missing reply means no execution.
                    if (stoppedAtFault)
                        notAttemptedCount++;
                    else
                        errors.Add(UnconfirmedWrite(i, batch[i]));
                }
                else if (itemResponse.Fault != null)
                {
                    stoppedAtFault = !options.ContinueOnError;
                    errors.Add(new BulkOperationError
                    {
                        Index = i,
                        RecordId = batch[i],
                        ErrorCode = itemResponse.Fault.ErrorCode,
                        Message = itemResponse.Fault.Message
                    });
                }
                else
                {
                    successCount++;
                }
            }

            if (notAttemptedCount > 0)
            {
                _logger.LogWarning(
                    "DeleteMultiple (standard) batch stopped at its first fault. Entity: {Entity}, Deleted: {Deleted}, " +
                    "Failed: {Failed}, NotAttempted: {NotAttempted}",
                    entityLogicalName, successCount, errors.Count, notAttemptedCount);
            }

            return new BulkOperationResult
            {
                SuccessCount = successCount,
                FailureCount = errors.Count,
                NotAttemptedCount = notAttemptedCount,
                Errors = errors,
                Duration = TimeSpan.Zero
            };
        }

        private static void ApplyBypassOptions(OrganizationRequest request, BulkOperationOptions options)
        {
            // Custom business logic bypass
            if (options.BypassCustomLogic != CustomLogicBypass.None)
            {
                var parts = new List<string>(2);
                if (options.BypassCustomLogic.HasFlag(CustomLogicBypass.Synchronous))
                    parts.Add("CustomSync");
                if (options.BypassCustomLogic.HasFlag(CustomLogicBypass.Asynchronous))
                    parts.Add("CustomAsync");
                request.Parameters["BypassBusinessLogicExecution"] = string.Join(",", parts);
            }

            // Power Automate flows bypass
            if (options.BypassPowerAutomateFlows)
            {
                request.Parameters["SuppressCallbackRegistrationExpanderJob"] = true;
            }

            // Duplicate detection
            if (options.SuppressDuplicateDetection)
            {
                request.Parameters["SuppressDuplicateDetection"] = true;
            }

            // Tag for plugin context
            if (!string.IsNullOrEmpty(options.Tag))
            {
                request.Parameters["tag"] = options.Tag;
            }
        }

        private bool TryExtractBulkApiErrors(
            Exception ex,
            List<Entity> batch,
            out List<BulkOperationError> errors,
            out int successCount)
        {
            errors = new List<BulkOperationError>();
            successCount = 0;

            // Check for Plugin.BulkApiErrorDetails in FaultException
            if (ex is System.ServiceModel.FaultException<Microsoft.Xrm.Sdk.OrganizationServiceFault> faultEx)
            {
                return TryExtractFromFault(faultEx.Detail, batch.Count, out errors, out successCount);
            }

            return false;
        }

        private bool TryExtractBulkApiErrorsForDelete(
            Exception ex,
            List<Guid> batch,
            out List<BulkOperationError> errors,
            out int successCount)
        {
            errors = new List<BulkOperationError>();
            successCount = 0;

            if (ex is System.ServiceModel.FaultException<Microsoft.Xrm.Sdk.OrganizationServiceFault> faultEx)
            {
                return TryExtractFromFaultForDelete(faultEx.Detail, batch, out errors, out successCount);
            }

            return false;
        }

        private bool TryExtractFromFault(
            Microsoft.Xrm.Sdk.OrganizationServiceFault fault,
            int batchCount,
            out List<BulkOperationError> errors,
            out int successCount)
        {
            errors = new List<BulkOperationError>();
            successCount = 0;

            if (fault.ErrorDetails.TryGetValue("Plugin.BulkApiErrorDetails", out var errorDetails))
            {
                try
                {
                    var details = JsonSerializer.Deserialize<List<BulkApiErrorDetail>>(
                        errorDetails.ToString()!,
                        BulkApiErrorDetailJsonOptions);
                    if (details != null)
                    {
                        var failedIndexes = new HashSet<int>(details.Select(d => d.RequestIndex));
                        successCount = batchCount - failedIndexes.Count;

                        errors = details.Select(d => new BulkOperationError
                        {
                            Index = d.RequestIndex,
                            RecordId = !string.IsNullOrEmpty(d.Id) ? Guid.Parse(d.Id) : null,
                            ErrorCode = d.StatusCode,
                            // No position in the text: Index carries the record's position in the whole input.
                            Message = "Bulk operation failed for this record"
                        }).ToList();

                        return true;
                    }
                }
                catch (JsonException)
                {
                    _logger.LogWarning("Failed to parse BulkApiErrorDetails");
                }
            }

            return false;
        }

        private bool TryExtractFromFaultForDelete(
            Microsoft.Xrm.Sdk.OrganizationServiceFault fault,
            List<Guid> batch,
            out List<BulkOperationError> errors,
            out int successCount)
        {
            errors = new List<BulkOperationError>();
            successCount = 0;

            if (fault.ErrorDetails.TryGetValue("Plugin.BulkApiErrorDetails", out var errorDetails))
            {
                try
                {
                    var details = JsonSerializer.Deserialize<List<BulkApiErrorDetail>>(
                        errorDetails.ToString()!,
                        BulkApiErrorDetailJsonOptions);
                    if (details != null)
                    {
                        var failedIndexes = new HashSet<int>(details.Select(d => d.RequestIndex));
                        successCount = batch.Count - failedIndexes.Count;

                        errors = details.Select(d => new BulkOperationError
                        {
                            Index = d.RequestIndex,
                            RecordId = d.RequestIndex < batch.Count ? batch[d.RequestIndex] : null,
                            ErrorCode = d.StatusCode,
                            // No position in the text: Index carries the record's position in the whole input.
                            Message = "Delete failed for this record"
                        }).ToList();

                        return true;
                    }
                }
                catch (JsonException)
                {
                    _logger.LogWarning("Failed to parse BulkApiErrorDetails for delete");
                }
            }

            return false;
        }

        // Contravariance makes a general IProgress<object> sink match both progress types.
        private static IProgress<BulkOperationResult>? GetPartialResultProgress(IProgress<ProgressSnapshot>? progress)
            => progress is IProgress<object> ? null : progress as IProgress<BulkOperationResult>;

        // A batch stops the run with this exception only when none of its records reached Dataverse or it was turned away.
        private static void SetPartialResult(Exception stop, BulkOperationResult completed, int recordsLeft)
        {
            if (stop is DataverseConnectionException connection)
                connection.PartialResult = completed with { NotAttemptedCount = completed.NotAttemptedCount + recordsLeft };
        }

        private void ReportCompletedBatches(
            IProgress<ProgressSnapshot>? progress, Func<BulkOperationResult> aggregate)
        {
            if (GetPartialResultProgress(progress) is { } partial)
            {
                try
                {
                    partial.Report(aggregate());
                }
                catch (Exception)
                {
                    // A reporting failure must not replace the original operation exception.
                    _logger.LogWarning("Could not report completed batches after a bulk operation stopped.");
                }
            }
        }

        /// <summary>
        /// Executes batches in parallel with pool-managed concurrency.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Uses Parallel.ForEachAsync with a high local limit, relying on
        /// the connection pool's semaphore to naturally limit concurrency. Tasks block on
        /// <see cref="IDataverseConnectionPool.GetClientAsync"/> when the pool is at capacity.
        /// </para>
        /// <para>
        /// This approach enables fair sharing between multiple concurrent consumers (e.g.,
        /// multiple entities importing in parallel, or multiple CLI commands sharing a pool).
        /// Each consumer's tasks queue on the pool semaphore rather than each consumer
        /// assuming it can use the full pool capacity.
        /// </para>
        /// </remarks>
        private async Task<BulkOperationResult> ExecuteBatchesParallelAsync<T>(
            List<List<T>> batches,
            Func<List<T>, CancellationToken, Task<BulkOperationResult>> executeBatch,
            BatchRun run,
            ProgressTracker tracker,
            IProgress<ProgressSnapshot>? progress,
            CancellationToken cancellationToken)
        {
            var allErrors = new ConcurrentBag<BulkOperationError>();
            var allCreatedIds = new ConcurrentBag<Guid>();
            var successCount = 0;
            var failureCount = 0;
            var notAttemptedCount = 0;
            var wasCancelled = 0; // 0 = false, 1 = true (for thread-safe flag)
            var accountedFor = 0; // records of the batches that returned a result
            var createdCount = 0;
            var updatedCount = 0;
            var hasUpsertCounts = 0; // 0 = false, 1 = true (for thread-safe flag)

            // Cap parallelism at pool capacity to prevent over-subscription during throttling.
            // When throttling occurs, connections hold semaphore slots while waiting on Retry-After,
            // reducing effective throughput. Using ProcessorCount * 4 on a 24-core machine spawns
            // 96 tasks that queue for ~20 pool slots, exceeding AcquireTimeout (120s).
            // The Min(CPU, Pool) approach respects both constraints.
            var cpuBasedLimit = Environment.ProcessorCount * 4;
            var poolCapacity = _connectionPool.GetTotalRecommendedParallelism();
            var effectiveParallelism = Math.Min(cpuBasedLimit, Math.Max(poolCapacity, 1));

            // Pair each batch with its start position in the whole input, fixed before any batch runs,
            // so a batch that completes out of order still reports its errors at their input positions.
            var offsetBatches = WithInputOffsets(batches);

            // An exception that left the loop body would make ForEachAsync cancel its own token. The other batches would take
            // that for a cancellation by the caller, and a request already sent could be broken off. So the first exception is
            // kept here, the batches that still wait are stopped, and requests already sent finish on the caller's token.
            Exception? failure = null;

            var execution = Parallel.ForEachAsync(
                offsetBatches,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = effectiveParallelism,
                    CancellationToken = cancellationToken
                },
                async (entry, _) =>
                {
                    if (Volatile.Read(ref failure) != null) return;
                    try
                    {
                        await RunBatchAsync(entry.Batch, entry.InputOffset);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        Interlocked.CompareExchange(ref failure, ex, null);
                        await run.StopAsync();
                    }
                });

            try
            {
                // When the caller also cancelled, the failure still says more.
                await Task.WhenAny(execution).ConfigureAwait(false);
                if (failure != null) ExceptionDispatchInfo.Throw(failure);
                await execution.ConfigureAwait(false);
            }
            // The caller cancelled. As in a run of one batch at a time, the result says what was written, and the batches
            // that never started were not attempted. ForEachAsync has joined all workers, so the counts are final (#2404).
            catch (OperationCanceledException) when (failure == null && cancellationToken.IsCancellationRequested &&
                GetPartialResultProgress(progress) == null)
            {
                var notStarted = batches.Sum(batch => batch.Count) - accountedFor;
                notAttemptedCount += notStarted;
                if (notStarted > 0) wasCancelled = 1;
            }
            catch (Exception ex)
            {
                // ForEachAsync has joined all workers. Only completed results contribute evidence.
                SetPartialResult(ex, Aggregate(), batches.Sum(batch => batch.Count) - accountedFor);
                ReportCompletedBatches(progress, Aggregate);
                throw;
            }

            return Aggregate();

            async Task RunBatchAsync(List<T> batch, int inputOffset)
            {
                // Acquire global batch slot from coordinator.
                // This ensures all concurrent bulk operations (e.g., multiple entities importing
                // in parallel) don't exceed the pool's total capacity.
                await using var slot = await _connectionPool.BatchCoordinator.AcquireAsync(run.Waiting);

                var batchResult = await executeBatch(batch, cancellationToken);
                run.Record(batchResult);

                // Aggregate results (thread-safe)
                Interlocked.Add(ref accountedFor, batch.Count);
                Interlocked.Add(ref successCount, batchResult.SuccessCount);
                Interlocked.Add(ref failureCount, batchResult.FailureCount);
                Interlocked.Add(ref notAttemptedCount, batchResult.NotAttemptedCount);
                if (batchResult.WasCancelled)
                {
                    Interlocked.Exchange(ref wasCancelled, 1);
                }

                foreach (var error in ToInputPositions(batchResult.Errors, inputOffset))
                    allErrors.Add(error);

                if (batchResult.CreatedIds != null)
                {
                    foreach (var id in batchResult.CreatedIds)
                        allCreatedIds.Add(id);
                }

                if (batchResult.CreatedCount.HasValue)
                {
                    Interlocked.Exchange(ref hasUpsertCounts, 1);
                    Interlocked.Add(ref createdCount, batchResult.CreatedCount.Value);
                }
                if (batchResult.UpdatedCount.HasValue)
                {
                    Interlocked.Exchange(ref hasUpsertCounts, 1);
                    Interlocked.Add(ref updatedCount, batchResult.UpdatedCount.Value);
                }

                // Report progress
                tracker.RecordProgress(batchResult.SuccessCount, batchResult.FailureCount);
                progress?.Report(tracker.GetSnapshot());
            }

            BulkOperationResult Aggregate() => new()
            {
                SuccessCount = successCount,
                FailureCount = failureCount,
                NotAttemptedCount = notAttemptedCount,
                WasCancelled = wasCancelled == 1,
                Errors = allErrors.OrderBy(e => e.Index).ToList(),
                Duration = TimeSpan.Zero,
                CreatedIds = allCreatedIds.Count > 0 ? allCreatedIds.ToList() : null,
                CreatedCount = hasUpsertCounts == 1 ? createdCount : null,
                UpdatedCount = hasUpsertCounts == 1 ? updatedCount : null
            };
        }

        /// <summary>
        /// Executes batches sequentially (one at a time).
        /// Used for single batches or when parallelism is unavailable.
        /// When an <see cref="AdaptiveSizer"/> is configured, records batch timing
        /// to allow the sizer to adjust for future operations.
        /// </summary>
        private async Task<BulkOperationResult> ExecuteBatchesSequentiallyAsync<T>(
            IReadOnlyList<List<T>> batches,
            Func<List<T>, CancellationToken, Task<BulkOperationResult>> executeBatch,
            BatchRun run,
            ProgressTracker tracker,
            IProgress<ProgressSnapshot>? progress,
            CancellationToken cancellationToken)
        {
            var allErrors = new List<BulkOperationError>();
            var allCreatedIds = new List<Guid>();
            var successCount = 0;
            var notAttemptedCount = 0;
            var wasCancelled = false;
            int? createdCount = null;
            int? updatedCount = null;

            foreach (var (batch, inputOffset) in WithInputOffsets(batches))
            {
                var batchStopwatch = AdaptiveSizer != null ? Stopwatch.StartNew() : null;

                BulkOperationResult batchResult;
                try
                {
                    batchResult = await executeBatch(batch, cancellationToken).ConfigureAwait(false);
                    run.Record(batchResult);
                }
                catch (Exception ex)
                {
                    // A later acquisition can fail before any of its records were dispatched.
                    SetPartialResult(ex, Aggregate(), batches.Sum(b => b.Count) - inputOffset);
                    ReportCompletedBatches(progress, Aggregate);
                    throw;
                }

                // Record batch timing for adaptive sizing. Records that were not sent took no time, so they don't count.
                if (batchStopwatch != null)
                {
                    batchStopwatch.Stop();
                    AdaptiveSizer!.RecordBatchResult(batch.Count - batchResult.NotAttemptedCount, batchStopwatch.Elapsed);
                }

                successCount += batchResult.SuccessCount;
                notAttemptedCount += batchResult.NotAttemptedCount;
                wasCancelled |= batchResult.WasCancelled;
                allErrors.AddRange(ToInputPositions(batchResult.Errors, inputOffset));

                if (batchResult.CreatedIds != null)
                {
                    allCreatedIds.AddRange(batchResult.CreatedIds);
                }

                // Aggregate upsert created/updated counts
                if (batchResult.CreatedCount.HasValue)
                {
                    createdCount = (createdCount ?? 0) + batchResult.CreatedCount.Value;
                }
                if (batchResult.UpdatedCount.HasValue)
                {
                    updatedCount = (updatedCount ?? 0) + batchResult.UpdatedCount.Value;
                }

                tracker.RecordProgress(batchResult.SuccessCount, batchResult.FailureCount);
                progress?.Report(tracker.GetSnapshot());
            }

            return Aggregate();

            BulkOperationResult Aggregate() => new()
            {
                SuccessCount = successCount,
                FailureCount = allErrors.Count,
                NotAttemptedCount = notAttemptedCount,
                WasCancelled = wasCancelled,
                Errors = allErrors,
                Duration = TimeSpan.Zero,
                CreatedIds = allCreatedIds.Count > 0 ? allCreatedIds : null,
                CreatedCount = createdCount,
                UpdatedCount = updatedCount
            };
        }

        /// <summary>
        /// Extracts the error code from an exception if it's a FaultException, otherwise returns -1.
        /// </summary>
        private static int ExtractErrorCode(Exception ex)
        {
            if (ex is FaultException<OrganizationServiceFault> faultEx)
            {
                return faultEx.Detail.ErrorCode;
            }
            return -1;
        }

        /// <summary>
        /// Extracts the most useful error message from an exception.
        /// For FaultException, uses Detail.Message which contains the actual Dataverse error.
        /// Falls back to ex.Message for other exception types.
        /// </summary>
        private static string GetExceptionMessage(Exception ex)
        {
            if (ex is FaultException<OrganizationServiceFault> faultEx
                && faultEx.Detail?.Message != null)
            {
                return faultEx.Detail.Message;
            }
            return ex.Message;
        }

        /// <summary>
        /// Formats a clean, single-line error message from a FaultException.
        /// Avoids the duplication that occurs in FaultException.ToString() where
        /// the message appears multiple times due to nested FaultDetail structure.
        /// </summary>
        /// <param name="faultEx">The FaultException to format.</param>
        /// <returns>Format: "{message} (ErrorCode: 0x{errorCode:X8})"</returns>
        private static string FormatCleanFaultMessage(FaultException<OrganizationServiceFault> faultEx)
        {
            var fault = faultEx.Detail;
            // Use IsNullOrEmpty to handle both null and empty string cases,
            // ensuring we fall back to faultEx.Message if fault.Message is empty.
            var message = !string.IsNullOrEmpty(fault?.Message) ? fault!.Message : faultEx.Message;
            var errorCode = fault?.ErrorCode ?? 0;
            return $"{message} (ErrorCode: 0x{errorCode:X8})";
        }

        /// <summary>
        /// Attempts to extract a field/attribute name from a Dataverse error message.
        /// </summary>
        /// <remarks>
        /// Common patterns:
        /// - "attribute 'fieldname'" or "field 'fieldname'"
        /// - "Entity 'entityname' With Id = ..." (indicates a lookup field)
        /// - "'fieldname' contains invalid data"
        /// </remarks>
        private static string? TryExtractFieldName(string message)
        {
            if (string.IsNullOrEmpty(message))
                return null;

            // Pattern: attribute 'fieldname' or field 'fieldname'
            var match = Regex.Match(message, @"(?:attribute|field)\s*['""](\w+)['""]", RegexOptions.IgnoreCase);
            if (match.Success)
                return match.Groups[1].Value;

            // Pattern: 'fieldname' contains invalid data
            match = Regex.Match(message, @"['""](\w+)['""]\s+contains", RegexOptions.IgnoreCase);
            if (match.Success)
                return match.Groups[1].Value;

            return null;
        }

        /// <summary>
        /// Creates a safe description of a field value for logging (no PII).
        /// </summary>
        private static string? DescribeFieldValue(Entity entity, string? fieldName)
        {
            if (string.IsNullOrEmpty(fieldName) || !entity.Contains(fieldName))
                return null;

            var value = entity[fieldName];
            return value switch
            {
                EntityReference er => $"{er.LogicalName}:{er.Id.ToString("D")[..8]}...",
                OptionSetValue osv => $"OptionSet({osv.Value})",
                Money m => $"Money({m.Value})",
                null => "null",
                _ => value.GetType().Name
            };
        }

        /// <summary>
        /// Creates a failure result for a batch of entities that failed due to a non-retryable error.
        /// </summary>
        private static BulkOperationResult CreateFailureResultForEntities(
            List<Entity> batch, Exception ex, IReadOnlyDictionary<Guid, int>? sharedTargets)
        {
            var errorCode = ExtractErrorCode(ex);
            var message = GetExceptionMessage(ex);
            var fieldName = TryExtractFieldName(message);

            // Analyze the batch failure to identify which record(s) caused the issue
            var diagnostics = AnalyzeBatchFailure(batch, ex);

            var errors = batch.Select((e, i) => new BulkOperationError
            {
                Index = i,
                RecordId = e.Id != Guid.Empty ? e.Id : null,
                ErrorCode = errorCode,
                Message = message,
                FieldName = fieldName,
                FieldValueDescription = DescribeFieldValue(e, fieldName),
                SharedUpdateTargetCounts = sharedTargets,
                Diagnostics = diagnostics.Count > 0 ? diagnostics : null
            }).ToList();

            return new BulkOperationResult
            {
                SuccessCount = 0,
                FailureCount = batch.Count,
                Errors = errors,
                Duration = TimeSpan.Zero
            };
        }

        /// <summary>
        /// Creates a failure result for a batch of IDs that failed due to a non-retryable error.
        /// </summary>
        private static BulkOperationResult CreateFailureResultForIds(List<Guid> batch, Exception ex)
        {
            var errorCode = ExtractErrorCode(ex);
            var message = GetExceptionMessage(ex);
            var fieldName = TryExtractFieldName(message);
            var shared = batch.Count > 1 && ex is FaultException<OrganizationServiceFault>;
            var ids = MissingIds(message);

            var errors = batch.Select((id, i) => new BulkOperationError
            {
                Index = i,
                RecordId = id,
                ErrorCode = errorCode,
                Message = message,
                FieldName = fieldName,
                // FieldValueDescription not available when only IDs are provided
                RefusedBatch = shared ? new RefusedBatch(batch.Count, NothingWritten: false, ids.Contains(id)) : null
            }).ToList();

            return new BulkOperationResult
            {
                SuccessCount = 0,
                FailureCount = batch.Count,
                Errors = errors,
                Duration = TimeSpan.Zero
            };
        }

        /// <summary>
        /// Gets the effective batch size, preferring the adaptive sizer's recommendation
        /// over the fixed option when an <see cref="AdaptiveSizer"/> is configured.
        /// </summary>
        private int GetEffectiveBatchSize(BulkOperationOptions options)
        {
            return AdaptiveSizer?.CurrentBatchSize ?? options.BatchSize;
        }

        /// <summary>
        /// Pairs each batch with the position of its first record in the whole input.
        /// Batches are cut from the input in order, so a batch starts where the ones before it end.
        /// </summary>
        private static List<(List<T> Batch, int InputOffset)> WithInputOffsets<T>(IReadOnlyList<List<T>> batches)
        {
            var result = new List<(List<T> Batch, int InputOffset)>(batches.Count);
            var offset = 0;
            foreach (var batch in batches)
            {
                result.Add((batch, offset));
                offset += batch.Count;
            }

            return result;
        }

        /// <summary>
        /// Turns the batch-relative <see cref="BulkOperationError.Index"/> of each error into the
        /// record's position in the whole input, as the property documents. Nothing else on the error changes.
        /// </summary>
        private static IEnumerable<BulkOperationError> ToInputPositions(
            IReadOnlyList<BulkOperationError> batchErrors,
            int inputOffset)
        {
            if (inputOffset == 0)
            {
                return batchErrors;
            }

            return batchErrors.Select(e => At(e, e.Index + inputOffset, e.RefusedBatch));
        }

        private static BulkOperationError At(BulkOperationError e, int index, RefusedBatch? refusedBatch) => new()
        {
            Index = index,
            IsUnconfirmed = e.IsUnconfirmed,
            RecordId = e.RecordId,
            ErrorCode = e.ErrorCode,
            Message = e.Message,
            FieldName = e.FieldName,
            FieldValueDescription = e.FieldValueDescription,
            SharedUpdateTargetCounts = e.SharedUpdateTargetCounts,
            Diagnostics = e.Diagnostics,
            RefusedBatch = refusedBatch
        };

        private static IEnumerable<List<T>> Batch<T>(IEnumerable<T> source, int batchSize)
        {
            var batch = new List<T>(batchSize);

            foreach (var item in source)
            {
                batch.Add(item);

                if (batch.Count >= batchSize)
                {
                    yield return batch;
                    batch = new List<T>(batchSize);
                }
            }

            if (batch.Count > 0)
            {
                yield return batch;
            }
        }

        /// <summary>
        /// Error detail structure returned by elastic table bulk operations.
        /// </summary>
        private class BulkApiErrorDetail
        {
            public int RequestIndex { get; set; }
            public string? Id { get; set; }
            public int StatusCode { get; set; }
        }

        /// <summary>
        /// Regex pattern to extract GUIDs from "Does Not Exist" error messages.
        /// </summary>
        private static readonly Regex MissingIdPattern = new(
            @"(?:With )?Ids? = ([0-9a-fA-F-]{36})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>The IDs that a "Does Not Exist" error mentions.</summary>
        private static HashSet<Guid> MissingIds(string message) =>
            MissingIdPattern.Matches(message)
                .Select(match => Guid.TryParse(match.Groups[1].Value, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .ToHashSet();

        /// <summary>
        /// Analyzes a batch failure to identify which record(s) caused the failure.
        /// </summary>
        /// <param name="batch">The batch of entities that failed.</param>
        /// <param name="exception">The exception that was thrown.</param>
        /// <returns>A list of diagnostics identifying problematic records.</returns>
        /// <remarks>
        /// <para>
        /// When a batch fails with a "Does Not Exist" error, this method:
        /// 1. Parses the error message to extract the missing reference ID(s)
        /// 2. Scans all records in the batch for EntityReference fields matching those IDs
        /// 3. Returns diagnostics identifying which record/field contains the problematic reference
        /// </para>
        /// <para>
        /// Special patterns detected:
        /// <list type="bullet">
        ///   <item><c>SELF_REFERENCE</c>: Record references itself (common in hierarchical entities)</item>
        ///   <item><c>SAME_BATCH_REFERENCE</c>: Record references another record in the same batch</item>
        ///   <item><c>MISSING_REFERENCE</c>: Record references an entity that doesn't exist in target</item>
        /// </list>
        /// </para>
        /// </remarks>
        public static IReadOnlyList<BatchFailureDiagnostic> AnalyzeBatchFailure(
            IReadOnlyList<Entity> batch,
            Exception exception)
        {
            ArgumentNullException.ThrowIfNull(batch);
            ArgumentNullException.ThrowIfNull(exception);

            var diagnostics = new List<BatchFailureDiagnostic>();
            var message = GetExceptionMessage(exception);

            var missingIds = MissingIds(message);

            if (missingIds.Count == 0)
            {
                // No GUIDs in error message - can't diagnose further
                return diagnostics;
            }

            // Build a set of IDs in this batch for detecting same-batch references
            var batchIds = new HashSet<Guid>(batch.Select(e => e.Id).Where(id => id != Guid.Empty));

            // Scan all records in the batch for references to missing IDs
            for (int i = 0; i < batch.Count; i++)
            {
                var entity = batch[i];

                foreach (var attr in entity.Attributes)
                {
                    if (attr.Value is EntityReference er && missingIds.Contains(er.Id))
                    {
                        // Determine the error pattern
                        string pattern;
                        string? suggestion = null;

                        if (er.Id == entity.Id)
                        {
                            pattern = "SELF_REFERENCE";
                            suggestion = "Record references itself. Consider two-pass import: create records first, then update self-references.";
                        }
                        else if (batchIds.Contains(er.Id))
                        {
                            pattern = "SAME_BATCH_REFERENCE";
                            suggestion = "Record references another record in the same batch that hasn't been created yet. Consider dependency-aware batching.";
                        }
                        else
                        {
                            pattern = "MISSING_REFERENCE";
                            suggestion = "Referenced record doesn't exist in target environment. Ensure the referenced entity is imported first.";
                        }

                        diagnostics.Add(new BatchFailureDiagnostic
                        {
                            RecordId = entity.Id,
                            RecordIndex = i,
                            FieldName = attr.Key,
                            ReferencedId = er.Id,
                            ReferencedEntityName = er.LogicalName,
                            Pattern = pattern,
                            Suggestion = suggestion
                        });
                    }
                }
            }

            return diagnostics;
        }
    }
}
